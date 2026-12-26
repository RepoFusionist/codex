//! Verify the accepted side of this exact connection before sending SOCKS credentials.
use super::{current_sid, image, process_parents, process_sid, same_path, started};
use anyhow::{Context, Result, bail};
use windows_sys::Win32::Foundation::ERROR_INSUFFICIENT_BUFFER;
use windows_sys::Win32::NetworkManagement::IpHelper::{
    GetExtendedTcpTable, MIB_TCPROW_OWNER_PID, TCP_TABLE_OWNER_PID_ALL,
};

fn peer_pid(client: Option<u16>, server: u16) -> Result<u32> {
    const AF_INET: u32 = 2;
    let mut words = vec![0u32; 4096];
    for _ in 0..4 {
        let mut bytes = u32::try_from(std::mem::size_of_val(&words[..]))?;
        // MIB_TCPTABLE_OWNER_PID starts with a DWORD followed by DWORD-aligned rows.
        let result = unsafe {
            GetExtendedTcpTable(
                words.as_mut_ptr().cast(),
                &mut bytes,
                0,
                AF_INET,
                TCP_TABLE_OWNER_PID_ALL,
                0,
            )
        };
        if result == ERROR_INSUFFICIENT_BUFFER && bytes <= 64 * 1024 * 1024 {
            words.resize((bytes as usize).div_ceil(4), 0);
            continue;
        }
        if result != 0 {
            bail!("cannot query local proxy socket ownership");
        }
        let count = words[0] as usize;
        if count > std::mem::size_of_val(&words[1..]) / size_of::<MIB_TCPROW_OWNER_PID>() {
            bail!("invalid socket owner table");
        }
        let rows = unsafe {
            std::slice::from_raw_parts(words[1..].as_ptr().cast::<MIB_TCPROW_OWNER_PID>(), count)
        };
        let loopback = u32::from_ne_bytes([127, 0, 0, 1]);
        if let Some(row) = rows.iter().find(|r| {
            let matches_peer = match client {
                Some(port) => {
                    r.dwState == 5
                        && r.dwRemoteAddr == loopback
                        && r.dwRemotePort as u16 == port.to_be()
                }
                None => r.dwState == 2, // LISTEN
            };
            matches_peer
                && r.dwLocalAddr == loopback
                && r.dwLocalPort as u16 == server.to_be()
                && r.dwOwningPid != 0
        }) {
            return Ok(row.dwOwningPid);
        }
    }
    bail!("cannot identify the accepted proxy socket")
}

pub(crate) fn verify_controller(address: &str, expected: u32) -> Result<()> {
    let address: std::net::SocketAddrV4 = address.parse()?;
    if !address.ip().is_loopback() || peer_pid(None, address.port())? != expected {
        bail!("unexpected kernel controller process");
    }
    Ok(())
}

pub(crate) fn verify_peer(client: u16, server: u16, expected: Option<u32>) -> Result<()> {
    let pid = peer_pid(Some(client), server)?;
    if let Some(known) = expected {
        // Either the child we just spawned or the SCM-validated kernel.
        if known != pid {
            bail!("unexpected local proxy process");
        }
    } else {
        let parent = *process_parents()?
            .get(&pid)
            .context("missing proxy parent")?;
        let sid = current_sid()?;
        let core = crate::core_path()?;
        let cli = core.with_file_name("codex.exe");
        let parent_image = image(parent)?;
        if !same_path(&image(pid)?, &core)
            || !(same_path(&parent_image, &cli)
                || same_path(&parent_image, &std::env::current_exe()?))
            || process_sid(pid)? != sid
            || process_sid(parent)? != sid
            || started(parent)? > started(pid)?
        {
            bail!("untrusted local proxy process");
        }
    }
    if peer_pid(Some(client), server)? != pid {
        bail!("local proxy owner changed");
    }
    Ok(())
}
