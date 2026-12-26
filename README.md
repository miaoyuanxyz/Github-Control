# GitHub-Control（GitHub 连接助手）

> 让 GitHub 在国内网络环境下也能稳定打开的 Windows 小工具。

## 前情提要

我是一个电脑小白，也是 GitHub 小白。这个程序全部由 DeepSeek 编写、整理和发布，我只写了这一段前情提要。

综合使用下来，目前有以下几个问题：

1. 使用这个代理连接网页时速度较慢，偶尔会出现加载不出来的情况；一般重新连接一下网络就能恢复。
2. 打开 GitHub 网站后，代理可能只对这个网站生效，再打开其他网页时可能会加载失败。
3. 目前没有其他大的问题。

我只是一个高中生，没学过电脑编程，也看不懂 DeepSeek 编写、整理的这段程序。条件有限，没有经济实力请更高级的 AI 来检查，所以没有让 DeepSeek 继续修改。如果有大佬看到这个小项目，有兴趣修改，我非常欢迎。我对 GitHub 也还没完全弄懂；如有想法，欢迎通过邮箱联系我：wuyue201028@qq.com。

---

## 简介

**GitHub-Control** 是一个面向 Windows 的小型网络助手，专门用来让 `github.com` 等 GitHub 相关网站在国内网络环境下也能打开。它的做法是：

- 在本机后台运行一个**只代理 GitHub 相关域名**的本地代理（默认 `127.0.0.1:18086`）；
- 通过免费、开源的 **Cloudflare WARP** 客户端 [`warp-plus`](https://github.com/bepass-org/warp-plus) 建立到 Cloudflare 网络的隧道；
- 只有访问 GitHub 系域名时才走这条隧道，**其他网站仍然直连**，不影响你正常上网；
- 附带一个**看门狗（Watchdog）**程序：万一代理进程意外退出或卡住，它会自动把代理重新拉起来，不用你手动重开。

整个项目只有两个自己写的 C# 源文件（`src/GitHubProxy.cs`、`src/Watchdog.cs`），不依赖任何第三方库，用 Windows 自带的 .NET Framework 编译器就能构建。

## 功能特性

- ✅ **只代理 GitHub**：`github.com`、`githubusercontent.com`、`githubassets.com`、`github.io`、`github.dev`、`github.blog`、`githubapp.com`、`githubcopilot.com`、`githubstatus.com`、`ghcr.io`、`git.io` 共 11 个域名后缀走代理，其余全部直连。
- ✅ **自动配置系统代理**：启动后自动设置当前用户的 Windows 系统代理，并在程序运行期间持续检查，被其他软件改掉会自动改回来。
- ✅ **自动恢复**：代理每隔 12 秒自检一次，连续 3 次失败会自动切换到下一个 WARP 接入点重启隧道。
- ✅ **看门狗兜底**：看门狗每几秒检查一次代理是否还活着，挂了会自动重启。
- ✅ **一键还原**：`GitHubProxy.exe --restore` 可恢复成启动前的代理设置。
- ✅ **单文件、零依赖**：不需要安装 .NET 运行时（Windows 10/11 自带 .NET Framework 4.x），不需要管理员权限。

## 目录结构

```
GitHub-Control/
├─ src/
│  ├─ GitHubProxy.cs      主程序：本地代理 + 自动设置系统代理 + 健康检查
│  └─ Watchdog.cs         看门狗：监控并自动重启主程序
├─ scripts/
│  └─ build.ps1           一键编译脚本（Windows PowerShell）
├─ .github/workflows/
│  └─ build.yml           GitHub Actions：推代码后自动编译并发布 Release
├─ LICENSE                开源许可证（MIT）
├─ .gitignore             不提交编译产物和日志
└─ README.md              本文件
```

> `warp-plus.exe` 是第三方程序，**不放在本仓库里**，构建脚本会自动从它的官方 GitHub Release 下载。

## 使用方法

### 方式一：直接下载编译好的程序（推荐给普通用户）

1. 打开本仓库右侧的 **Releases（发行版）** 页面。
2. 下载最新的 `GitHub-Control-win-x64.zip`，解压到一个**不含中文和空格**的目录，例如 `D:\GitHubProxy`。
3. 双击 `GitHubProxy.exe`。窗口出现后不要关，保持它在后台运行即可。
4. 之后正常用浏览器打开 <https://github.com> 就行。

> 第一次启动时，程序会自动下载 `warp-plus.exe`（约 20 MB）并注册一个免费的 WARP 设备，需要等待十几秒到一分钟。请保持网络畅通。

### 方式二：自己从源码编译

需要 Windows 10/11 和 PowerShell 5.1 及以上版本（系统自带）：

```powershell
# 在仓库根目录执行
powershell -ExecutionPolicy Bypass -File scripts\build.ps1
```

编译完成后，产物在 `dist\` 目录下：`GitHubProxy.exe` 和 `Watchdog.exe`。

### 命令行参数

| 命令 | 作用 |
| --- | --- |
| `GitHubProxy.exe` | 启动主程序（默认行为） |
| `GitHubProxy.exe --restore` | 关闭代理并恢复启动前的系统代理设置 |
| `Watchdog.exe` | 启动看门狗（它会自动拉起主程序） |

## 工作原理

```
浏览器 ──▶ 系统代理 127.0.0.1:18086（GitHubProxy.exe）
                │
                ├─ 目标是 GitHub 系域名 ──▶ 本地 SOCKS5 127.0.0.1:8086（warp-plus.exe）
                │                                   │
                │                                   └─▶ Cloudflare WARP 隧道 ──▶ GitHub
                │
                └─ 目标是其他网站 ──▶ 直接连接
```

1. **`GitHubProxy.exe`** 在 `127.0.0.1:18086` 上开一个 HTTP 代理，同时把当前用户的 Windows 系统代理（注册表 `HKCU\...\Internet Settings`）设为它。设置前会把原来的值备份到 `proxy-backup.txt`。
2. 收到请求后，它检查目标域名是否在 GitHub 白名单里：
   - 是 → 通过本地的 `warp-plus.exe` SOCKS5 端口（`127.0.0.1:8086`）转发；
   - 否 → 直接连目标服务器。
3. **`warp-plus.exe`** 是开源项目 [bepass-org/warp-plus](https://github.com/bepass-org/warp-plus) 的官方 Windows 程序，负责用 Cloudflare WARP 协议建立隧道。它会在本机自动选择可用的 WARP 接入点。
4. **`Watchdog.exe`** 独立运行，负责在 `GitHubProxy.exe` 或 `warp-plus.exe` 异常时把它们重启，保证长时间挂机不掉线。

### 常见问题

**Q：为什么打开别的网页会加载失败？**
A：正常情况下不会，因为非 GitHub 的网站是直连的。如果遇到，先试试重连网络或重启程序；如果问题还在，欢迎反馈。

**Q：安全吗？**
A：本程序只修改当前用户的系统代理设置，不安装任何驱动或证书，也不需要管理员权限。所有代码都在 `src/` 里，只有几百行，可以自行审阅。`warp-plus.exe` 是第三方开源软件，请只从官方地址下载（构建脚本和程序内置的自动下载都指向官方 Release）。

**Q：怎么彻底关闭？**
A：在任务管理器里结束 `Watchdog.exe` 和 `GitHubProxy.exe`（以及 `warp-plus.exe`），或者先运行 `GitHubProxy.exe --restore` 再结束进程。程序退出时会尽量把系统代理恢复原样。

**Q：会不会影响游戏、下载或其他软件？**
A：不会。只有上面列出的 GitHub 相关域名走代理，其他流量都是直连，系统代理也不会影响游戏客户端。

**Q：我用的是 Windows 7 可以吗？**
A：理论上可以（只要有 .NET Framework 4.x），但没有测试过，建议使用 Windows 10 或 11。

## 参与贡献

- 发现 Bug 或有改进想法：直接在本仓库提 **Issue**。
- 想改代码：Fork 本仓库，修改后提 **Pull Request**。
- 也可以直接发邮件：<wuyue201028@qq.com>。

这个项目很小，但很欢迎任何形式的帮助：哪怕只是帮忙测试一下、提个建议、改一下文案。

## 致谢

- [`warp-plus`](https://github.com/bepass-org/warp-plus)（MIT）：本项目使用的 WARP 隧道客户端。
- 所有愿意花时间看一眼这个小项目的人。

## 许可证

本项目以 [MIT License](LICENSE) 开源。
