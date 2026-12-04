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

双击输出目录里的 `WakfuCompanion.exe`。发布包不包含 .NET 和完整网页。运行需要
[.NET 8 Desktop Runtime 和 ASP.NET Core Runtime（Windows x64）](https://dotnet.microsoft.com/download/dotnet/8.0)。
缺少运行库时，.NET 启动器会弹出安装提示，无需安装 SDK。

首次连接时，内置状态页会显示下载状态。下载并验证完整网页后会自动打开主界面。
已经下载过的用户可以离线启动。开发者可用 `--site public` 直接启动仓库里的前端。
调试可以加 `--headless`、`--no-update`、`--logs <目录>` 和 `--state <目录>`。

## 读档和更新

- 自动在 Windows 的 Roaming AppData 下寻找 Zaap 的沃土日志，默认目录为
  `%AppData%\zaap\gamesLogs\wakfu\logs`。找不到或有多套客户端时，可以用托盘的
  「选择日志目录」指定同时包含两份日志的文件夹。网页底部的「本地服务」显示实际选中的目录。
- Helper 只处理完整行，日志缩短或内容被替换后会生成新文件代次。浏览器在同一标签按 F5 时
  会接回两份日志的进度，重建当前战斗和最近战斗历史。关闭网页期间本体仍可访问文件，
  第一期的解析仍由网页执行。
- 两份原始日志只经同源回环接口提供给本地网页。该地址和原 GitHub Pages 的浏览器存储分开，
  首次切换可用页面已有的追踪器、生产计算等导入导出功能迁移数据。
- GitHub Pages 和 Oracle 发布流程都会运行 `helper/build-frontend.py`，产生同版本的发布清单、
  ZIP 和 SHA-256。Helper 启动及每 30 分钟检查镜像；新包验证通过才切换。网页刷新加载
  新版，当前页面使用完整的原版本资源。断网或更新失败时继续用已有的网页。
- 本期更新只替换网页资源，不替换可执行文件。状态及下载缓存保存在
  `%LocalAppData%\WakfuCompanion`。挂机神器是独立项目。
- 正常启动直接显示主界面。服务失联或日志持续不可读时，页面才显示对应的操作提示。

## 清理

从托盘退出后运行 `WakfuCompanionCleanup.exe`。确认后，它清除 `%LocalAppData%\WakfuCompanion` 中
的网页缓存、更新和日志目录偏好，以及旧版在 `%TEMP%\.net\WakfuCompanion` 的运行库临时文件。
便携包里的两个 EXE 可在退出后直接删除。若要同时移除网页设置，在浏览器清除
`http://127.0.0.1:18432` 的站点数据。游戏原始日志不在这些位置。
