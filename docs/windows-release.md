# Windows 定制版构建与发布

本分支包含 Rust 运行时、C# 配置器、WebView2 前端、ProxyBridge 原生组件和专用测试源码。`Debug/` 集中整理本项目的调试/回归测试入口，Rust 和原生组件的模块目录也包含随源码维护的测试输入；构建日志、运行状态、用户配置、订阅、节点、令牌、对话记录和 `.workbuddy` 数据不进入 Git。

## 目录和交付边界

- `codex-rs/`：Rust CLI、专用代理和服务源码。
- `configurator/`：C# Windows 配置器源码，项目文件为 `configurator/CodexProxySetup.csproj`。
- `web-preview/`：配置器内嵌的 WebView2 前端源码。
- `third_party/proxybridge/`：ProxyBridge C 源码和测试输入。
- `scripts/`：构建和桌面路径登记脚本。Windows PowerShell 脚本按 Windows PowerShell 5.1 兼容语法维护。
- `build-tools/PublicPackager/`：把已验证的运行时文件生成 `runtime.zip`、清单和许可证包。
- `build-tools/PublicAudit/`：检查安装器、内嵌资源、运行时哈希和私密指纹。
- `Debug/`：测试脚本和测试项目，详见 `Debug/README.md`。

Git 只保存可审查的源码和测试输入。`CodexProxySetup.exe`、`runtime.zip`、`notices.zip` 等大文件通过 GitHub Release 资源分发，不提交到 Git 历史。Release 资源中也不包含订阅、节点、登录状态、用户配置、对话、日志或 `.workbuddy` 数据。

## 构建前提

目标环境是 Windows x64。需要：

- Windows PowerShell 5.1（不要用 PowerShell 7 验证构建脚本兼容性）。
- `codex-rs/rust-toolchain.toml` 指定的 Rust 版本、Visual Studio C++ 工具链、Windows SDK、.NET 8 SDK 和 Node.js。
- 固定版本的 Mihomo 1.19.32、WinDivert 2.2.2 以及 `rg.exe`。脚本会校验固定 SHA-256；不要用未校验的替代文件。
- 工作区父目录中的 `.toolchain/` 和 `third-party/` 材料。构建脚本从仓库父目录寻找它们，因此建议保持如下布局：

```text
工作区/
├─ .toolchain/
├─ third-party/
└─ codex-publish/       # 本仓库
```

不要把 `.toolchain/`、私有配置或用户目录复制到仓库。缺少固定材料时应先补齐材料，不要把本机路径写进源码。

已有多工作树工作区中的 `runtime/build-dedicated-runtime-with-progress.ps1` 默认使用已合并的 `codex-publish/`，可通过 `-SourceDirectory` 显式指定其他源码树；日志和状态记录实际源码目录。Cargo 缓存统一使用工作区的 `runtime/compile-target/`。一键 CMD 不固定并行度，默认按 CPU 核数计算，需要时使用 `-BuildJobs` 覆盖。离线模式缺少依赖或 Rusty V8 缓存时应先补齐缓存，不会自动切换联网构建。

安装器运行时清单必须保留 `codex-package.json`、`codex-path/rg.exe` 和 `codex-resources/` 下的命令执行及沙箱设置助手。新版 CLI 从包元数据读取版本并发现内置工具；元数据版本从当前源码的 Cargo 工作区版本生成，不能写死旧版号。打包、解包和 PublicAudit 使用一致的 15 个文件清单，嵌套路径仅允许上述三个固定助手路径。

配置器与带专用发行标记的普通 CLI 统一使用当前用户目录下的 `.codex/`，不因继承了 `CODEX_HOME` 而切换；默认目录尚未存在时也不回退到其他配置。模型缓存、专用代理配置及独立网络入口沿用这一用户目录。内部 `proxy` 子命令仍接受服务流程显式传入的目录；后台服务继续使用受保护的私有配置副本。配置器内部显式目录使用可恢复的作用域，服务准备子进程单独传入 `CODEX_HOME`。测试使用显式临时目录作用域，未带发行标记的上游测试程序保留原有临时 `CODEX_HOME` 隔离能力。此规则不会修改用户级环境变量或迁移已有配置。

模型缓存由上游模型管理器按账号、版本和有效期正常读取和刷新，不再自动注入 `model_catalog_json` 静态覆盖；用户在主配置或命令行中显式设置的模型目录仍按原有优先级生效。代理配置无法读取时，独立环境入口必须报错，不能当作“代理未启用”继续请求。停用时遇到损坏的代理设置，先在同一私有目录保留 `settings.invalid-*.bak` 原始备份，再写入停用状态；启用操作不会自动覆盖损坏设置。回滚会继续尝试所有配置文件、CLI 两个作用域及服务恢复，不能因第一项失败而跳过后续恢复；回滚不完整时保留新运行时以免留下悬空指向。

当前 Windows SDK 材料需要包含 `volatileaccessu.lib`；`scripts/cache-windows-sdk.cjs` 已将它纳入官方 SDK 的提取列表。Rusty V8 缓存按版本分别保存，升级依赖时不会覆盖旧版本缓存。

## 从新克隆开始

```powershell
git clone https://github.com/god13913/codex.git codex-publish
Set-Location .\codex-publish

# 前端依赖和构建产物
npm.cmd --prefix .\web-preview ci
npm.cmd --prefix .\web-preview run build

# 先做快速 Rust 检查；该命令使用 Windows PowerShell 5.1
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass `
  -File .\scripts\build-dedicated-proxy.ps1 `
  -Stage Check -TargetDirectory ..\runtime\compile-target
```

`Check` 不生成安装器。日常迭代优先使用 `Check`、`Test` 或 `Dev`，保留 `TargetDirectory` 以复用 Cargo 缓存；不要为了普通改动删除缓存，也不要使用 `-FreshBuild`。

## 生成运行时和安装器

以下 `$repo`、`$core` 和 `$rg` 必须替换为本机实际路径；`$core` 是已通过固定哈希校验的 Mihomo，`$rg` 是外部提供的 `rg.exe`，不能指向仓库的输出目录。

```powershell
$repo = (Get-Location).Path
$target = Join-Path (Split-Path $repo -Parent) 'runtime\compile-target'
$runtime = Join-Path (Split-Path $repo -Parent) 'runtime\public-runtime'
$core = 'D:\trusted-materials\mihomo-1.19.32\mihomo.exe'
$rg = 'D:\trusted-materials\rg.exe'

# Release 会重新链接全部发布机器码，但会复用 $target 中的 Cargo 缓存。
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass `
  -File "$repo\scripts\build-dedicated-proxy.ps1" `
  -Stage Release -DesktopOnly -BuildJobs 4 `
  -CorePath $core -RgPath $rg `
  -TargetDirectory $target -OutputDirectory $runtime

# 生成 runtime.zip、runtime-manifest.json 和 notices.zip。
dotnet run --project "$repo\build-tools\PublicPackager\PublicPackager.csproj" `
  -c Release -- "$repo" "$runtime"

# 只改 C# 时无需重新编译 Rust；只需确保 Assets 中已有上一步生成的资源。
dotnet publish "$repo\configurator\CodexProxySetup.csproj" `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -o "$repo\runtime\installer-publish"
```

前端源码有改动时，先重新运行 `npm.cmd --prefix "$repo\web-preview" run build`；只改 C# 时不需要重复前端构建。安装器项目会把 `web-preview/dist/index.html`、`configurator/Assets/runtime.zip`、`runtime-manifest.json` 和 `notices.zip` 内嵌到单文件 EXE。

## 发布前审计

`PublicAudit` 要求审计目录中只能有待审计的一个 EXE。因此不要直接把含有其他文件的 `installer-publish` 目录作为审计目录：

```powershell
$audit = Join-Path (Split-Path $repo -Parent) 'runtime\audit-tmp'
New-Item -ItemType Directory -Path $audit -Force | Out-Null
Copy-Item "$repo\runtime\installer-publish\CodexProxySetup.exe" "$audit\CodexProxySetup.exe" -Force

dotnet run --project "$repo\build-tools\PublicAudit\PublicAudit.csproj" `
  -c Release -- "$repo" "$audit\CodexProxySetup.exe"
```

只有审计通过后，才把 EXE 复制为发布文件名：

```powershell
$release = Join-Path (Split-Path $repo -Parent) 'release'
New-Item -ItemType Directory -Path $release -Force | Out-Null
Copy-Item "$audit\CodexProxySetup.exe" "$release\CodexProxySetup.exe" -Force
Get-FileHash "$release\CodexProxySetup.exe" -Algorithm SHA256
```

审计通过只能证明安装器结构、内嵌资源、运行时哈希和公开包私密指纹符合要求；它不等于已验证真实桌面会话、账户请求或 QUIC 数据面。真实桌面验证应在用户授权的全新桌面重启后进行。

## C# 配置器的快速迭代

只修改 `configurator/` 下的 C# 文件时，不需要重新编译 Rust：

```powershell
dotnet publish .\configurator\CodexProxySetup.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -o .\runtime\installer-publish
```

如果配置器仍在运行并锁定旧 EXE，请先退出配置器，再替换 `release/CodexProxySetup.exe`。不需要按名称强制结束其他进程，也不要覆盖 GitHub 上的旧 Release 资源；新版本使用新的 tag。

## 测试

测试入口和说明集中在 `Debug/README.md`。不依赖真实二进制的测试可以直接运行；需要桌面或运行时 EXE 的测试必须显式传入本机路径。测试输出应放在仓库外的临时目录，不能把 `.log`、JSON 状态文件、订阅或用户配置复制回仓库。

正式 Release 至少应记录以下结果：前端构建成功、Rust Release 构建成功、`runtime.zip` 清单与文件哈希一致、`notices.zip` 可读、单文件 EXE 为有效 Windows PE、`PublicAudit` 通过且私密指纹命中为 0。
