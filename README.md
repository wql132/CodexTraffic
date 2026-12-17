# CodexTraffic

在 Windows 桌面查看 ChatGPT 和 Codex 的今日用量与实时网速。浮窗默认置顶，单击即可展开两个应用各自的下载量和上传量。

**[下载 GitHub 最新发布版（Windows x64）](https://github.com/wql132/CodexTraffic/releases/latest/download/CodexTraffic.exe)** · [查看版本与校验文件](https://github.com/wql132/CodexTraffic/releases/latest)

## 圣诞树皮肤

从 1.1.0 起，首次启动默认显示圣诞树。右键浮窗或托盘图标，取消勾选「圣诞树皮肤」即可恢复经典深蓝，重新勾选可随时换回。选择会自动保存。圣诞树、积雪和灯串均为内置静态矢量图形，换肤时后台统计继续运行。

<p>
  <img src="christmas-compact.png" width="264" alt="圣诞树浮窗，薄荷绿代表下载，金色代表上传">
  <img src="christmas-details.png" width="332" alt="圣诞树皮肤的应用流量明细">
</p>

## 经典深蓝皮肤

<p>
  <img src="compact.png" width="204" alt="置顶小浮窗，显示今日流量和实时上下行速度">
  <img src="details.png" width="332" alt="展开查看 ChatGPT 和 Codex 的流量明细与最近一分钟的网速">
</p>

*界面截图使用示例数据。*

## 启动

1. 将 `CodexTraffic.exe` 放在想要长期保留的位置，双击运行。程序已内嵌界面和图标。
2. Windows 如提示管理员授权，请确认后启动。程序需要读取 Windows 实时网络事件。绿点表示正在统计，橙点表示采集或存储需要检查。
3. 如需每次登录时启动，右键浮窗勾选「登录时启动」。移动 EXE 后，重新勾选一次即可更新快捷方式。

适用于 Windows 10 / 11 x64，使用 .NET Framework 4.8。已在 Windows 10 x64 上实测。发布的 EXE 未进行代码签名，可用同版 SHA-256 校验文件核对下载内容。

## 使用

| 操作 | 效果 |
| --- | --- |
| 单击浮窗 | 查看今天、昨天或本月的分应用统计。向下箭头代表下载，向上箭头代表上传 |
| 拖动小浮窗或明细标题栏 | 调整位置，下次启动恢复 |
| 单击右上角折叠按钮 | 收起明细 |
| 右键浮窗或系统托盘图标 | 切换圣诞树皮肤、置顶、登录启动，或隐藏浮窗、退出统计 |
| 单击托盘图标 | 恢复隐藏的浮窗，或切换明细 |
| 再次双击 EXE | 唤出已有实例，避免重复计数 |

隐藏浮窗后统计继续。选择「退出统计」会保存数据并结束后台进程。

## 统计范围

- 通过 Windows ETW 的 `Microsoft-Windows-Kernel-Network` 实时事件，按进程统计 TCP 和 UDP 收发字节，支持 IPv4 和 IPv6。从程序启动时开始记录，按本地时间跨日累计。退出期间的流量无法追溯。
- `ChatGPT.exe` 归入 ChatGPT，`codex.exe`、OpenAI Codex 目录下的辅助程序和应用包内的 Codex 工具归入 Codex。共享进程的网络请求按进程归属统计，无法进一步细分到单次对话。独立浏览器里的 ChatGPT 网页和外部命令行工具不计入。
- 系统或环境变量配置了本机代理时，计入应用连接代理端口的流量，跳过其他回环连接。代理转发、协议开销和重传等会使结果与运营商账单存在差异。自定义本地代理若未配置在系统或代理环境变量中，可能漏计。
- 显示单位按 1024 进位。小浮窗每秒刷新，展开后显示最近 60 秒的上下行曲线。

## 数据与隐私

统计保存在 `%LOCALAPPDATA%\CodexTraffic\days.tsv`，按日期、ChatGPT 下载、ChatGPT 上传、Codex 下载、Codex 上传排列，单位为字节。浮窗位置和显示偏好保存在同目录的 `widget.ini`。每 10 秒有变化时保存一次，正常退出时再保存。程序在本机处理网络事件，只保存用量和显示偏好，不保存请求内容、网址或 IP 地址，也不向远端发送统计。

## 从源码构建

在项目根目录打开 Windows PowerShell，运行以下命令。

```powershell
.\Build.ps1
```

脚本使用本机 .NET Framework 64 位 C# 编译器、WPF 和 Windows Forms，无需还原第三方依赖。生成的 `dist\CodexTraffic.exe` 可以单独复制运行。

## 移除

先在右键菜单中取消「登录时启动」，再选择「退出统计」。删除 EXE 即可移除程序。需要保留历史统计时，请保留 `days.tsv`。
