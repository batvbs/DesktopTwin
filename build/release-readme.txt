DesktopTwin v{{VERSION}}
========================================

DesktopTwin-{{VERSION}}.exe
  自带 .NET 运行时；仍依赖 Windows 的 RDP ActiveX、子会话能力及系统组件。

DesktopTwin-{{VERSION}}-NET11.exe
  需要 .NET 11 Desktop Runtime：
  https://dotnet.microsoft.com/download/dotnet/11.0

两种包使用同一套功能，程序清单都要求管理员权限。
两种包均需要支持 x86-64-v2（包括 SSE4.2 和 POPCNT）的处理器。
首次连接前会说明启用系统 Child Sessions 功能。
关闭并确认或退出会注销分身，结束里面的程序，请先保存。

画面仍经过子会话和显示路径，不保证零延迟、固定帧率或固定内存占用。
程序内密码保存与自动登录已移除；Windows 出现凭据框时请自行输入。
旧版设置继续沿用，Automation 数据保留但不解密或用于连接。
UU 切换、热键、视角锁定与串流修复已移除；升级时清理旧版热键代理。
系统文件只检测，不由程序替换或修复；需要修复时请自行运行 sfc /scannow。

当前使用与排查说明：
https://github.com/crazysmile-PhD/DesktopTwin/blob/v{{VERSION}}/README.md
https://github.com/crazysmile-PhD/DesktopTwin/blob/v{{VERSION}}/docs/troubleshooting.md

SHA256
DesktopTwin-{{VERSION}}.exe
  {{SHA256_STANDALONE}}
DesktopTwin-{{VERSION}}-NET11.exe
  {{SHA256_FRAMEWORK}}

PowerShell 校验：
  Get-FileHash ".\DesktopTwin-{{VERSION}}.exe" -Algorithm SHA256

哈希一致只表示与这里的参考文件相同，不等于安全或签名认证。
