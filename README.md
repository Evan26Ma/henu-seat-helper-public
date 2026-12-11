# 河大座位助手

面向河南大学同学的开源 Windows x64 桌面工具。可以查询图书馆预约、在座位图上选择目标座位、立即预约，也可以设置每日自动预约。发布文件已包含 .NET 运行时，下载后可直接打开。

![河大座位助手主页](docs/images/06-home-dashboard.png)

## 小白下载与快速上手

| 项目 | 信息 |
| --- | --- |
| 下载地址 | [百度网盘永久下载链接](https://pan.baidu.com/s/1YkCT9DNCkUupboiI7seP_g?pwd=3ig4) |
| 提取码 | `3ig4` |
| 成品文件名 | `河大座位助手.exe` |
| 系统要求 | Windows x64 独立单文件，无需额外安装运行库 |
| 文件大小 | 约 33.7 MB（35,314,600 字节） |
| SHA256 | `E124109DFAD86FEB0CCB9DE28E477851AEB4DC82D2F91C8E60F79F628601B7CD` |

1. 下载 `河大座位助手.exe`，放到桌面或自己的固定文件夹，双击打开。
2. 跟着新手向导登录河大账号，选择预约日期、校区、阅览室和座位。
3. 按需要开启每日自动抢座，再点「完成设置，进入主页」。也可以在主页点「马上帮我抢座」，手动预约一次。

**[查看详细图文使用说明](使用说明.md)**，了解 Windows 首次打开提示、滑块辅助登录、走廊选座和托盘退出。上方截图为演示数据。

## 账号与预约规则

- 助手同一时间使用一个学号。通过学号和密码登录并保存后，每次查座、抢座或退座前都会自动重新登录。学校系统同一时间仅支持单设备在线，在手机或网页端登录后，助手提示重新登录属正常现象。
- 为防止恶意抢座，每日自动预约时间默认且最早为北京时间 `07:00`。设置页面只接受 `07:00` 或更晚的时间。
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

脚本会验证 V4 密文在北京时间跨天前后是否一致。如需与旧版 CAS 密码加密实现比较，可将自己信任的 `cache-encrypt.js` 路径作为第一个参数传入，也可以设置 `$env:HENU_REFERENCE_CRYPTO`。

## 发布

从仓库根目录运行发布脚本。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1
```

脚本生成 `dist/河大座位助手.exe`。这是面向 `win-x64` 的自包含、压缩 Release 单文件。首次发布可能需要下载目标平台的运行时包。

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
