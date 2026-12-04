桌面分身 DesktopTwin v{{VERSION}}
========================================

这里有两个版本，功能完全一样，选一个用就行。

DesktopTwin-{{VERSION}}.exe
  自带 .NET 运行时，双击就能跑，不需要装任何东西。
  体积大（约 70 MB），第一次启动会稍微慢一点。
  >>> 不确定选哪个就选这个。

DesktopTwin-{{VERSION}}-NET10.exe
  体积小（约 10 MB），但需要先安装 .NET 10 桌面运行时，否则会提示缺少运行时。
  下载地址：https://dotnet.microsoft.com/download/dotnet/10.0
  选「.NET Desktop Runtime」，不是「ASP.NET Core Runtime」。
  适合已经装了 .NET 10 的机器，或者想省磁盘空间的场景。

----------------------------------------
注意事项（两个版本相同）
----------------------------------------

  * 必须以管理员权限运行（程序清单要求，会弹 UAC）
  * 放到固定目录再用，不要留在下载文件夹里
  * 首次启动会提示「会修改系统级 Child Sessions 开关」，确认后才会启动
  * 文件名可以随便改，放在带中文或空格的路径下也不影响运行

首次使用建议先看「控制中心 → 诊断 → 诊断与修复…」，
它会列出当前环境里可能影响启动的问题。

----------------------------------------
校验值（SHA256）
----------------------------------------

DesktopTwin-{{VERSION}}.exe
  {{SHA256_STANDALONE}}

DesktopTwin-{{VERSION}}-NET10.exe
  {{SHA256_FRAMEWORK}}

校验方法：在文件所在目录打开 PowerShell，执行

  Get-FileHash ".\DesktopTwin-{{VERSION}}.exe" -Algorithm SHA256

把输出的 Hash 和上面那串逐字符比对。一致说明文件在下载过程中没被动过；
不一致就别运行，重新下载一次。
