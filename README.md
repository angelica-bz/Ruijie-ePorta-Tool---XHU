# Ruijie ePorta Tool

锐捷 ePorta Web 认证客户端，适用于西华大学校园网。

![.NET Framework 4.8](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?logo=dotnet)
![Windows](https://img.shields.io/badge/platform-Windows-0078D6?logo=windows)
![Version](https://img.shields.io/badge/version-2.1.0-blue)
![License](https://img.shields.io/badge/license-AGPL--3.0-blue.svg)

## 功能

- 图形化连接、断开校园网
- 支持电信、移动、联通、校内网、办公网
- 断线自动重连
- 自动获取认证所需参数，无需手动抓包和填写
- 自动选择可用的校园网网络接口
- 支持开机自启
- 支持保存账号配置，密码使用 Windows DPAPI 加密存储

## 界面预览（旧版截图）

| 状态页面                                   | 配置页面                                 |
| ------------------------------------------ | ---------------------------------------- |
| ![状态页面](screenshots/page-status.png)  | ![配置页面](screenshots/page-config.png) |

## 下载

前往 [Releases](https://github.com/angelica-bz/Ruijie-ePorta-Tool---XHU/releases/latest) 下载最新版本。

解压到当前用户可写的目录，运行 `Ruijie ePorta Tool.exe`。请勿在压缩包内直接运行。

### 从旧版升级

从托盘菜单退出旧程序，备份原目录，**只替换同名 EXE**。保留原来的 `config.yml`，v2.1.0 沿用 v4 格式。旧版 v3 配置会在正常加载时先备份再迁移。遇到不支持的版本、损坏或无法读取的配置，程序会停止覆盖该文件。若改变安装路径，请重新设置开机自启。

## 使用

首次运行后：

1. 打开「配置」页面。
2. 填写学号和密码。
3. 选择对应的网络类型。
4. 点击「保存配置」。
5. 回到「状态」页面，点击「连接」。

状态页分别显示校园网会话、校园门户和外网探测结果。外网可达时，校园认证仍可能待确认。此时程序会继续探测，只有发现校方登录页和有效参数后才会提交账号。

- 开启「自动重连」会立即重新检测。间隔可设为 1–99 秒。连续失败会逐步延长等待时间，抢占保护首次至少等待 12 秒，之后按 15、30、60、120 秒退避，且不短于配置间隔。
- 点击「断开」会暂停本次运行的自动重连，即使登出未成功也会暂停。点击「连接」或关闭后重新开启自动重连可恢复。下次启动沿用已保存的开关。
- 遇到验证码或明确的账号拒绝，自动提交会暂停。请在校园门户完成验证，或检查账号和服务后重新保存、连接。
- 关闭窗口会隐藏到托盘。需要完全结束程序时，请使用托盘菜单的「退出」。

## 网络类型

根据你使用的校园网选择：

| 网络类型 | 适用情况 |
| -------- | -------- |
| 电信网   | 电信宽带 |
| 移动网   | 移动宽带 |
| 联通网   | 联通宽带 |
| 校内网   | 校园内网 |
| 办公网   | 办公区域 |

当前 ePortal Web 认证中，学号直接作为账号使用，网络类型由程序自动提交对应的服务选项。

> `@96301`、`@cmccgx`、`@unicom` 属于宽带拨号账号的用户名后缀语义，不是本工具当前 ePortal Web 登录时的学号格式。

## 常见问题

### 点击连接后认证失败

检查学号、密码以及网络类型是否正确。

### 提示找不到可访问的校园认证网络

确认电脑已经连接西华大学校园网，并检查 VPN、TUN 等虚拟网络软件是否影响网络连接。

程序会自动选择可用的网络接口。

### 换电脑后需要重新输入密码

密码使用 Windows DPAPI 保存，与当前 Windows 用户和设备环境相关。将配置文件复制到其他电脑后，需要重新输入密码。

### 门户要求验证码

正常情况下无需验证码。

如果门户临时要求验证码，程序会提示需要人工处理。

### 配置文件在哪里

`config.yml` 与程序位于同一目录。

要删除已保存的密码，请在配置页面选择「清除已保存密码」，确认后保存，无需同时输入新密码。修改学号并沿用旧密码时需要确认。

密码使用当前 Windows 用户的 DPAPI 保护。学号、服务和设置仍可读，旧版备份也可能包含敏感信息。日志位于程序目录下的 `logs`，分享前请检查并移除个人信息。

当前校方门户入口使用 HTTP。客户端要求门户明确启用密码加密，校验公钥格式并限制跳转。HTTP 无法验证下发公钥的来源，请仅在可信校园网内使用。

## 开机自启

在状态页设置「开机自启」。程序优先使用当前用户登录时触发的计划任务，无法注册时可回退到当前用户的 Run 项。启动后驻留托盘。请避免同时手工添加启动快捷方式。

## 从源码构建

开发环境：

- Windows
- Visual Studio 2022
- .NET Framework 4.8

使用 Visual Studio 打开：

```text
Ruijie-WPF.sln
```

然后生成解决方案。

也可以使用 MSBuild：

```powershell
msbuild Ruijie-WPF.sln /t:Rebuild /p:Configuration=Release
```

Release 输出在 `Ruijie-WPF\bin\Release\`，Debug 输出在 `Ruijie-WPF\bin\Debug\`。两个目录各自读取配置，不会自动复制旧 `bin\` 目录中的账号。测试方法和真实验收的注意事项见 [贡献指南](CONTRIBUTING.md)。

## 项目说明

本项目基于 [Redlnn/Ruijie-ePorta-Tool](https://github.com/Redlnn/Ruijie-ePorta-Tool) 的思路进行 WPF + VB.NET 实现。

UI 使用了 [Plain Craft Launcher](https://github.com/Meloong-Git/PCL) 的部分控件与动画相关代码。

## 许可证

本项目采用 [AGPL-3.0](LICENSE) 许可证。
