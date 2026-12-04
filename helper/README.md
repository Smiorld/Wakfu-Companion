# 沃土伴侣本体

独立的 Windows 托盘程序。它从本机读取沃土日志，在浏览器打开
`http://127.0.0.1:18432/`。战斗、聊天、材料和部族仍通过现有网页 JS 处理。

## 运行

在仓库根目录运行开发版（需要 .NET 8 SDK）：

```powershell
dotnet run --project helper/WakfuCompanion.csproj -- --site public
```

或生成 Windows x64 便携包：

```powershell
.\helper\build-portable.ps1
```

双击输出目录里的 `WakfuCompanion.exe`。Windows x64 便携版自带 .NET 运行库，
无需预装 .NET 或重启，不包含完整网页。

首次连接时，内置状态页显示启动资源的加载进度。首页、脚本和样式备齐后自动打开主界面，
其余文件在页面请求时加载。已有启动缓存时可以离线打开，未曾加载的资源须联网。
开发者可用 `--site public` 直接启动仓库里的前端。
调试可以加 `--headless`、`--no-update`、`--logs <目录>` 和 `--state <目录>`。
运行 `dotnet run --project tests/helper/FrontendStoreSmoke.csproj` 可测试双镜像、按需加载和缓存。

## 读档和更新

- 自动在 Windows 的 Roaming AppData 下寻找 Zaap 的沃土日志，默认目录为
  `%AppData%\zaap\gamesLogs\wakfu\logs`。找不到或有多套客户端时，可以用托盘的
  「选择日志目录」指定同时包含两份日志的文件夹。网页底部的「本地服务」显示实际选中的目录。
- Helper 只处理完整行，日志缩短或内容被替换后会生成新文件代次。浏览器在同一标签按 F5 时
  会接回两份日志的进度，重建当前战斗和最近战斗历史。关闭网页期间本体仍可访问文件，
  第一期的解析仍由网页执行。
- 两份原始日志只经同源回环接口提供给本地网页。该地址和原 GitHub Pages 的浏览器存储分开，
  首次切换可用页面已有的追踪器、生产计算等导入导出功能迁移数据。
- 推送到 `master` 或 `main` 会自动发布到 GitHub Pages 和 Oracle。两边都运行
  `helper/build-frontend.py`，发布普通网页、`frontend-latest.json`、不可变的版本清单和
  按 SHA-256 寻址的资源。Oracle 先发布资源再切换最新指针，并保留历史清单和资源。
- Helper 优先下载 gzip 版清单，解压后按原清单的 SHA-256 校验。普通 JSON 仍保留，兼容旧版。
- Helper 启动及每 30 分钟检查镜像。启动资源校验通过才启用新版，已打开的页面仍使用
  原版本清单。资源从首选镜像获取，失败则向另一镜像请求同一个哈希；相同内容跨版本复用。
  断网或更新失败时继续使用已有缓存。旧 ZIP 协议的现有本地缓存也可以启动。
- 本期更新只替换网页资源，不替换可执行文件。状态及下载缓存保存在
  `%LocalAppData%\WakfuCompanion`。挂机神器是独立项目。
- 正常启动直接显示主界面。服务失联或日志持续不可读时，页面才显示对应的操作提示。

## 清理

从托盘退出后运行 `WakfuCompanionCleanup.exe`。确认后，它清除 `%LocalAppData%\WakfuCompanion` 中
的网页缓存、更新和日志目录偏好，以及 `%TEMP%\.net\WakfuCompanion` 的运行库临时文件。
便携包里的两个 EXE 可在退出后直接删除。若要同时移除网页设置，在浏览器清除
`http://127.0.0.1:18432` 的站点数据。游戏原始日志不在这些位置。
