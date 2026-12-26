// Included once by ProxyBridge.c. Only the SCM service arms this policy.
// Persistent blocks survive process loss. Higher-weight soft permits in the
// same private sublayer exist only for the lifetime of the forwarding session.
#include <initguid.h>
#include <fwpmu.h>
#include <sddl.h>
#pragma comment(lib, "fwpuclnt.lib")

// Key suffix 0 = sublayer, 1..4 = {desktop,CLI} x {IPv4,IPv6}.
// The elevated installer uses the same keys for rollback and explicit recovery.
static const GUID guard_layer = {0x79de148e,0x52d2,0x465a,{0xaf,0x42,0x86,0x7c,0x04,0x93,0xd4,0}};
static SRWLOCK guard_lock = SRWLOCK_INIT;
static HANDLE guard_session;
static BOOL guard_failed;

static void guard_revoke(void)
{
    AcquireSRWLockExclusive(&guard_lock);
    guard_failed = TRUE;
    if (guard_session) {
        FwpmEngineClose0(guard_session);
        guard_session = NULL;
    }
    ReleaseSRWLockExclusive(&guard_lock);
}

static DWORD guard_filters(HANDLE engine, FWP_BYTE_BLOB **apps, FWP_BYTE_BLOB *owner, BOOL live)
{
    FWPM_FILTER_CONDITION0 conditions[4] = {0};
    FWPM_FILTER0 filter = {0};
    DWORD result;
    conditions[0].fieldKey = FWPM_CONDITION_ALE_APP_ID;
    conditions[0].matchType = FWP_MATCH_EQUAL;
    conditions[0].conditionValue.type = FWP_BYTE_BLOB_TYPE;
    conditions[1].fieldKey = FWPM_CONDITION_ALE_USER_ID;
    conditions[1].matchType = FWP_MATCH_EQUAL;
    conditions[1].conditionValue.type = FWP_SECURITY_DESCRIPTOR_TYPE;
    conditions[1].conditionValue.sd = owner;
    conditions[2].fieldKey = FWPM_CONDITION_FLAGS;
    conditions[2].matchType = FWP_MATCH_FLAGS_NONE_SET;
    conditions[2].conditionValue.type = FWP_UINT32;
    conditions[2].conditionValue.uint32 = FWP_CONDITION_FLAG_IS_LOOPBACK;
    conditions[3].fieldKey = FWPM_CONDITION_IP_PROTOCOL;
    conditions[3].matchType = FWP_MATCH_EQUAL;
    conditions[3].conditionValue.type = FWP_UINT8;

    filter.displayData.name = live ? L"Codex proxy active transport" : L"Codex proxy offline protection";
    filter.subLayerKey = guard_layer;
    filter.flags = live ? 0 : FWPM_FILTER_FLAG_PERSISTENT;
    filter.weight.type = FWP_UINT8;
    filter.weight.uint8 = live ? 12 : 1;
    filter.numFilterConditions = live ? 4 : 3;
    filter.filterCondition = conditions;
    filter.action.type = live ? FWP_ACTION_PERMIT : FWP_ACTION_BLOCK;

    result = FwpmTransactionBegin0(engine, 0);
    if (result != ERROR_SUCCESS) return result;
    if (!live) {
        FWPM_SUBLAYER0 layer = {0};
        layer.subLayerKey = guard_layer;
        layer.displayData.name = L"Codex dedicated proxy";
        layer.flags = FWPM_SUBLAYER_FLAG_PERSISTENT;
        layer.weight = 0x4010;
        result = FwpmSubLayerAdd0(engine, &layer, NULL);
        if (result != ERROR_SUCCESS && result != FWP_E_ALREADY_EXISTS) goto abort_tx;
    }
    for (int i = 0; i < 4; i++) {
        conditions[0].conditionValue.byteBlob = apps[i / 2];
        filter.layerKey = (i & 1) ? FWPM_LAYER_ALE_AUTH_CONNECT_V6 : FWPM_LAYER_ALE_AUTH_CONNECT_V4;
        if (!live) {
            filter.filterKey = guard_layer;
            filter.filterKey.Data4[7] = (BYTE)(i + 1);
            result = FwpmFilterDeleteByKey0(engine, &filter.filterKey);
            if (result != ERROR_SUCCESS && result != FWP_E_FILTER_NOT_FOUND) goto abort_tx;
        }
        for (int protocol = 0; protocol < (live ? 2 : 1); protocol++) {
            conditions[3].conditionValue.uint8 = protocol ? IPPROTO_UDP : IPPROTO_TCP;
            result = FwpmFilterAdd0(engine, &filter, NULL, NULL);
            if (result != ERROR_SUCCESS) goto abort_tx;
        }
    }
    return FwpmTransactionCommit0(engine);
abort_tx:
    FwpmTransactionAbort0(engine);
    return result;
}

PROXYBRIDGE_API DWORD ProxyBridge_ArmGuard(const WCHAR *desktop, const WCHAR *cli, const WCHAR *sid)
{
    FWP_BYTE_BLOB *apps[2] = {NULL, NULL};
    FWP_BYTE_BLOB owner = {0};
    PSECURITY_DESCRIPTOR sd = NULL;
    WCHAR acl[256];
    HANDLE engine = NULL;
    FWPM_SESSION0 session = {0};
    DWORD result = ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&guard_lock);
    if (!running || guard_failed || guard_session || !desktop || !cli || !sid ||
        !ProxyBridge_GetTcpRelayPort()) goto done;
    if (swprintf_s(acl, 256, L"D:(A;;0x1;;;%ls)", sid) < 0 ||
        !ConvertStringSecurityDescriptorToSecurityDescriptorW(acl, SDDL_REVISION_1, &sd, &owner.size))
        goto done;
    owner.data = (BYTE *)sd;
    result = FwpmGetAppIdFromFileName0(desktop, &apps[0]);
    if (result) goto done;
    result = FwpmGetAppIdFromFileName0(cli, &apps[1]);
    if (result) goto done;
    result = FwpmEngineOpen0(NULL, RPC_C_AUTHN_WINNT, NULL, NULL, &engine);
    if (result) goto done;
    result = guard_filters(engine, apps, &owner, FALSE);
    if (result) goto done;
    session.flags = FWPM_SESSION_FLAG_DYNAMIC;
    result = FwpmEngineOpen0(NULL, RPC_C_AUTHN_WINNT, NULL, &session, &guard_session);
    if (result) goto done;
    result = guard_filters(guard_session, apps, &owner, TRUE);
    if (result) {
        FwpmEngineClose0(guard_session);
        guard_session = NULL;
    }
done:
    if (engine) FwpmEngineClose0(engine);
    for (int i = 0; i < 2; ++i) if (apps[i]) FwpmFreeMemory0((void **)&apps[i]);
    if (sd) LocalFree(sd);
    ReleaseSRWLockExclusive(&guard_lock);
    return result;
}
