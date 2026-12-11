# 座位预约助手

<img src="docs/images/project-logo.png" alt="座位预约助手 Logo" width="96" align="right">

开源 Windows x64 图书馆座位预约桌面工具。可以查询座位预约、在座位图上选择目标座位、立即预约，也可以设置每日定时预约。发布文件已包含 .NET 运行时，下载后可直接打开。

![座位预约助手主页](docs/images/06-home-dashboard.png)

## 小白下载与快速上手

| 项目 | 信息 |
| --- | --- |
| 下载地址 | [百度网盘永久下载链接](https://pan.baidu.com/s/1BM3WvZv3djwwfxAz9ohQQw?pwd=5rqd) |
| 提取码 | `5rqd` |
| 成品文件名 | `座位预约助手.exe` |
| 系统要求 | Windows x64 独立单文件，无需额外安装运行库 |
| 文件大小 | 约 33.8 MB（35,460,897 字节） |
| SHA256 | `08985BA8C5A125955DC52D5E0F1CF5B85C261824A9F59E1D42EE72F4334DB6AF` |

1. 下载 `座位预约助手.exe`，放到桌面或自己的固定文件夹，双击打开。
2. 跟着新手向导登录校园账号，选择预约日期、校区、阅览室和座位。
3. 按需要开启每日定时预约，再点「完成设置，进入主页」。也可以在主页点「马上帮我预约」，手动预约一次。

**[查看详细图文使用说明](使用说明.md)**，了解 Windows 首次打开提示、滑块辅助登录、走廊选座和托盘退出。上方截图为演示数据。

## 使用须知

- **开源初衷**：作者在备考期间曾因早起手动选座却频繁遇到异常约走、甚至了解到有人付费代约而深受困扰。本项目最初只写给自己日常使用（不参与热门座位的激进竞争）；如今临近考试已不再使用图书馆，特将工具优化为普通同学也能直接上手的单文件版本开源——一方面帮助认真备考的同学公平约座，另一方面也供图书馆老师参考，协助完善对自动化预约的识别与防范。
- **安全与审计**：项目完全开源，不含后门或破坏性代码，也不向任何第三方发送或收集账号数据；账号密码仅由你的 Windows 在本机加密保存、直连校园系统。如仍有顾虑，欢迎把全部源码发给任意 AI 工具审计后再用。
- **功能收敛**：为规范预约秩序，本项目已主动做功能限制——每日定时预约最早固定为北京时间 `07:00`，二楼、三楼走廊仅支持预约明确选中的目标座位（禁用附近自动选座与任意空位）。
- **交流与反馈**：QQ 交流群 **`180619156`**；遇到问题欢迎直接在仓库提 **Issue**，如果想自己动手修 Bug，也可以下载 **WorkBuddy** 辅助定位和修改。

## 账号与预约规则

- 助手同一时间使用一个学号。通过学号和密码登录并保存后，每次查座、预约或退座前都会自动重新登录。校园系统同一时间仅支持单设备在线，在手机或网页端登录后，助手提示重新登录属正常现象。
- 为规范预约秩序，每日定时预约时间默认且最早为北京时间 `07:00`。设置页面只接受 `07:00` 或更晚的时间。
- 二楼、三楼走廊使用 `exact` 策略，必须明确选择至少一个目标座位。这两个区域禁止自动选择附近座位或任意空位。
- 关闭窗口后，助手会留在 Windows 托盘。定时任务需要电脑保持开机、唤醒和联网。要结束后台运行，可右键点击托盘里的助手图标，再选「彻底退出」。

## 开发与测试

在 Windows 上安装 .NET 8 SDK，从仓库根目录打开 PowerShell，再运行以下命令。

```powershell
dotnet build HenuSeatTurbo.sln
dotnet run --project tests/HenuSeatTurbo.Tests/HenuSeatTurbo.Tests.csproj
```

应用和测试项目使用 .NET 8，无额外 NuGet 包依赖。测试项目包含本地模拟服务回归。运行应用项目可以做演示自检或本地测速。

```powershell
dotnet run --project src/HenuSeatTurbo/HenuSeatTurbo.csproj -- --smoke-check
dotnet run --project src/HenuSeatTurbo/HenuSeatTurbo.csproj -- --bench
```

`--smoke-check` 验证本地演示页面与服务。`--bench` 报告本地加密、选座以及模拟预约与结果核验的耗时。真实预约时间取决于网络和学校服务的响应。

如果装有 Node.js，可从仓库根目录运行加密兼容性检查。

```powershell
node scripts/verify-crypto-compat.mjs
```

脚本会验证 V4 加密结果在北京时间跨天前后是否一致。如需与旧版 CAS 密码加密实现比较，可将自己信任的 `cache-encrypt.js` 路径作为第一个参数传入，也可以设置 `$env:HENU_REFERENCE_CRYPTO`。

## 发布

从仓库根目录运行发布脚本。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
```

脚本生成 `dist/座位预约助手.exe`。这是面向 `win-x64` 的自包含、压缩 Release 单文件。首次发布可能需要下载目标平台的运行时包。

缓存、中间文件和验收副本默认保存在仓库下的 `.build-tmp`。发布前可设置 `$env:HENU_BUILD_TMP` 指定其他目录。脚本会输出 `henu-publish-out` 下的验收副本路径和成品的 SHA256，退出时恢复调用进程的环境变量。

## 目录

| 路径 | 内容 |
| --- | --- |
| `src/HenuSeatTurbo/Core/` | 登录、凭据存储、预约、选座和基准测试 |
| `src/HenuSeatTurbo/Server/` | 本地服务 |
| `src/HenuSeatTurbo/Platform/` | Windows 应用窗口、托盘和开机设置 |
| `src/HenuSeatTurbo/Ui/` | 嵌入发布文件的向导与主页 |
| `tests/HenuSeatTurbo.Tests/` | 可执行的回归测试项目 |
| `scripts/` | 发布和加密兼容性检查脚本 |
| `docs/images/` | 演示模式下拍摄的使用说明配图 |
| `使用说明.md` | 面向同学的图文使用说明 |

## 隐私

正常使用时，助手连接学校服务完成登录、查座、预约和退座。登录凭据提交给学校登录服务，不会发给第三方。滑块验证由使用者在登录窗口中亲自完成。提交预约后，助手会重新查询并核对结果。

Windows 会为当前用户加密保存密码、登录状态和设置。默认数据目录是 EXE 旁的 `HenuSeatData`。换电脑或换 Windows 用户后需要重新登录。请将数据目录和日志留在本机。
