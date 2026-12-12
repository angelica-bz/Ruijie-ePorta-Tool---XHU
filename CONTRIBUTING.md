# 贡献指南

## 构建项目

请参考 [README - 构建方法](README.md#从源码构建)。

## 运行测试

在仓库根目录打开 PowerShell，先生成 Release。WPF 程序需要显式等待进程并读取退出码。

```powershell
$exe = (Resolve-Path '.\Ruijie-WPF\bin\Release\Ruijie ePorta Tool.exe').Path
$log = Join-Path (Split-Path $exe) 'test-result.txt'
$process = Start-Process -FilePath $exe -ArgumentList '--test' -Wait -PassThru -RedirectStandardOutput $log
Get-Content $log
if ($process.ExitCode -ne 0) { throw "离线测试失败 ($($process.ExitCode))" }
```

- `--test` 运行离线测试。测试在 `Ruijie-WPF\Modules\Tests\`。用 `RunTest` 注册用例，新模块在 `ModTestSuite.RunAllTests` 登记。网络、时钟和配置使用模拟对象或隔离文件。
- `--ui-test` 需要交互式 Windows 桌面。将上面命令中的 `--test` 换成 `--ui-test`，检查页面切换、控件数量、监控订阅、隐藏与恢复、日志滚轮。退出码 0 表示通过。
- `--exit-test=4` 走托盘退出路径。分别单独运行、搭配 `--exit-hide`、搭配 `--background`，核实对应 EXE 路径的进程先出现并在退出后归零。自检不启动生产监控，慢请求下的取消另由离线测试覆盖。

## 现场诊断和验收

- `--diagnose` 和 `--preflight` 为只读网络检查，依赖本机配置和校园网络。预检默认也跑离线测试，附加 `--preflight-quick` 可跳过。预检就绪表示具备验收条件。成功发现登录页时仍需登录。分享输出前请移除个人信息和本机地址。
- **`--accept` 和 `--e2e` 会真实登出、登录并可能断网。** 仅在允许中断的校园网环境中运行，先从托盘退出正常实例。可附加 `--bind=本机IPv4` 指定出口。遇到验证码或账号拒绝时需要人工处理，恢复可能失败。
- `--accept-no-reconnect` 作为 `--accept` 的附加选项仅跳过最后一次断线重连，前面的登录和登出仍会执行。验收包含外网检查，应使用有外网权限的账号。退出码 0 为通过，1 为失败，2 为未就绪，3 为需验证码。旧 `--e2e` 把验证码映射为 1。
- 以上主命令每次只能选择一个。CI 运行离线测试及本地回环测试，不连接校园网。

## HTTP 回环测试

在 Windows x64 上生成项目后执行 `.\tests\Test-Loopback.ps1 -Configuration Release`。脚本用 .NET Framework 自带的编译器生成隔离的测试进程，临时监听 `127.0.0.1` 的系统分配端口。它检查实际 POST 的请求头、表单编码及 302 处理，只使用合成数据。

### 线程必须是后台线程

`RunInNewThread`（`ModBase.vb`）的 `IsBackground` **默认为 True**，请勿改回。
CLR 只要发现任何一个**前台**线程存活就不会结束进程 —— 曾因此出现
「托盘已消失、内存从约 30 MB 降到约 20 MB，但 Task Manager 里进程还在」的缺陷。
长时间运行的循环（如动画线程）除设为后台线程外，还必须提供明确的停止路径。

### 日志分两级

- `Log()` / `Log(ex, desc)` —— 走 `Debug.Write`，只有调试器或控制台重定向时可见
- `TraceLifecycle()` —— **同时写每日日志文件**，用于低频、诊断价值高的事件
  （线程启停、退出各阶段）。不要滥用，否则会刷满用户日志。

## 代码风格

- 语言：VB.NET
- 缩进：4 空格
- 命名：遵循 .NET 常规命名约定
- 注释：核心逻辑请添加中文注释，重点说明**为什么**这么写
- 行尾：CRLF；编码：UTF-8

项目根目录包含 `.editorconfig` 文件，支持该规范的编辑器会自动应用。

### 请勿写入的内容

提交前请确认源码与文档中**不含**以下真实数据：

- 真实学号、密码（明文或密文）
- 真实的 `queryString`、Cookie / JSESSIONID
- 本机特有的 IP 地址

测试用例请使用合成数据（例如 `192.0.2.0/24` 这类文档专用网段）。

## 提交 PR 流程

1. Fork 本仓库
2. 创建功能分支 (`git checkout -b feature/your-feature`)
3. 提交更改 (`git commit -m 'feat: 添加某功能'`)
4. 推送到 Fork 仓库 (`git push origin feature/your-feature`)
5. 提交 Pull Request

## Issue 提交

请使用提供的 Issue 模板，填写完整信息。
