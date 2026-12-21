<div id="top" align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.webp">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/hero-light.webp">
  <img alt="OFPlayer Community：本地优先的 Windows 音乐与视频播放器" src="docs/images/hero-light.webp" width="100%">
</picture>

<h3>干净漂亮的界面，深思熟虑的功能，纯粹的本地视听体验</h3>

<p><sub>音乐能跨越我们与彼此之间的偏见，跨越时间与空间，传达作者的想法。</sub></p>

[![CI](https://img.shields.io/github/actions/workflow/status/Oakflat/OFPlayerCommunity/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/Oakflat/OFPlayerCommunity/actions/workflows/ci.yml)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0076FD?style=flat-square)
![WinUI 3](https://img.shields.io/badge/WinUI-3-0076FD?style=flat-square)
![Rust](https://img.shields.io/badge/Rust-audio%20core-E8572A?style=flat-square&logo=rust&logoColor=white)
[![License](https://img.shields.io/badge/License-MIT%20%2F%20Apache--2.0-555?style=flat-square)](LICENSE)
[![Stars](https://img.shields.io/github/stars/Oakflat/OFPlayerCommunity?style=flat-square&color=555)](https://github.com/Oakflat/OFPlayerCommunity/stargazers)

**简体中文** · [English](README.en.md)

[全新界面](#全新界面) · [功能](#功能) · [架构](#架构) · [快速开始](#快速开始) · [数据与隐私](#数据与隐私) · [许可](#许可)

</div>

<br>

**OFPlayer Community** 是用于 Windows 的开源音乐与视频播放器，接替早期 Tauri 社区版。可以直接导入本机文件，也可以连接自己的 WebDAV 或 Navidrome 曲库。使用这些功能无需 OFPlayer 商业账号。[数据与隐私](docs/privacy.md)

可以在 [Releases](https://github.com/Oakflat/OFPlayerCommunity/releases/latest) 直接下载 **26.0.5** Windows 安装程序或便携压缩包，也可以按下方[快速开始](#快速开始)从源码构建。

## 全新界面

这一代社区版的界面已整体重做：曲库、播放栏、歌词、队列和托盘直接沿用主线 WinUI 的界面与交互，不再是另写的极简歌曲列表。

<table>
  <tr>
    <td width="50%" valign="top">
      <b>原生侧栏</b><br>
      <sub>224/48 DIP 双态布局与逐帧宽度过渡，动态音乐图标和智能歌单分组，刷新时保留滚动、焦点与选中状态。</sub>
    </td>
    <td width="50%" valign="top">
      <b>主线播放栏</b><br>
      <sub>上一首/下一首、顺序/循环/随机、进度、音量、输出设备与歌曲详情，和主线客户端一致。</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <b>纯原生沉浸播放</b><br>
      <sub>基于 D3D11/HLSL 流体着色器与定时歌词的纯原生 WinUI 3 沉浸页，支持 0px 贴边全屏，无需 WebView2。</sub>
    </td>
    <td width="50%" valign="top">
      <b>纯原生桌面歌词胶囊</b><br>
      <sub>零 WebView2 的原生桌面悬浮歌词窗口，支持位置锁定、实时频谱律动与丰富的外观自定义。</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <b>动态背景与冬日主题</b><br>
      <sub>浅色 / 深色主题、D3D11 封面模糊与深度亚克力背景，支持季节性冬日装饰主题。</sub>
    </td>
    <td width="50%" valign="top">
      <b>刮削器、工具箱与托盘常驻</b><br>
      <sub>内置本地元数据刮削、音乐工具箱、独立文件播放器、任务栏封面预览与主线托盘常驻。</sub>
    </td>
  </tr>
</table>

<div align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/video-dark.webp">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/video-light.webp">
  <img alt="OFPlayer Community 本机视频播放界面" src="docs/images/video-light.webp" width="100%">
</picture>
<sub>本机视频：外挂/内嵌字幕、倍速、全屏与播放进度记忆</sub>
</div>

## 功能

<table>
  <tr><th width="140" align="left">模块</th><th align="left">支持能力</th></tr>
  <tr><td><b>本机音乐</b></td><td>并行快速索引、专辑年份/歌手浏览、音频元数据总览、搜索筛选、无限制曲库与歌单、收藏、M3U 导入、听歌统计日历、队列编辑与排序、TTML/LRC 定时歌词与偏移写回、多引擎音频输出（Default/WASAPI/XAudio2/DSD）与信号链路透视</td></tr>
  <tr><td><b>播放与工具</b></td><td>主线播放栏、纯原生 D3D11 沉浸播放与歌词胶囊、D3D11 动态背景、11 源本地元数据刮削器、独立音乐工具箱、独立文件播放器、任务栏封面预览、托盘与关闭行为设置</td></tr>
  <tr><td><b>第三方媒体库</b></td><td>用户配置的 WebDAV、Navidrome/Subsonic；连接管理、浏览及下载缓存播放</td></tr>
  <tr><td><b>本机视频</b></td><td>本地视频文件播放、外挂/内嵌字幕（含 UTF-8/BOM 规范化、时间同步、外观与台词检索）、倍速、A–B 循环、逐帧定位、截图、贴边全屏与播放进度自动恢复</td></tr>
</table>

> [!NOTE]
> 社区版专注本机播放，以下能力不在其中：
> - 设备配对、OFPlayer 串流、handoff、Together 和官方云曲库
> - 账号系统、登录同步及许可证购买流程
> - 官方自动更新服务与商店专用打包分发流程

## 架构

```mermaid
flowchart LR
    UI["纯原生 WinUI 3 + D3D11<br/>曲库 · 播放栏 · 沉浸页 · 歌词胶囊 · 工具箱"]
    Video["Windows Media<br/>本机视频"]
    Tools["Rust 工具进程<br/>music-tools"]
    Host["Rust host<br/>播放会话 · 音频引擎 · 刮削器"]
    Core["Rust 内核<br/>音频 · 快速索引 · 歌词 · 媒体库"]

    UI -- 本地进程通信 --> Host
    Host --> Core
    UI --> Tools
    UI --> Video
```

音乐播放状态由原生 host 统一维护。视频在 WinUI 进程内播放：切换到视频时释放音乐输出，返回音乐时停止视频。应用退出后回收自己的原生子进程。

<details>
<summary><b>仓库结构</b></summary>
<br>

| 路径 | 职责 |
| :--- | :--- |
| `crates/community-core` | 本地音频引擎、快速索引、曲库、歌词、导入、元数据刮削服务、第三方媒体库与旧数据迁移 |
| `crates/community-host` | 音乐播放会话、实时电平与本地进程通信 |
| `crates/music-scraper` | 本地多源音乐元数据与歌词/头像刮削库 |
| `crates/music-tools` | 独立本地音乐工具工作进程（`ofplayer-music-tools.exe`） |
| `src-winui/OFPlayer.Community` | 纯原生 WinUI 3 界面、D3D11/HLSL 沉浸与背景、系统媒体控制与任务栏预览 |
| `src-winui/OFPlayer.Community.Presentation` | 主线播放器的纯展示、协议与交互逻辑 |
| `src-winui/OFPlayer.WindowsMedia` | Windows 本地视频后端 |
| `src-winui/*.Tests`、`tests` | 托管测试、协议测试、原生进程契约与依赖边界测试 |

</details>

## 快速开始

> [!TIP]
> 如果只是直接安装使用，请前往 [Releases](https://github.com/Oakflat/OFPlayerCommunity/releases/latest) 下载 **26.0.5** Windows 安装程序（`OFPlayer-Community-Setup-26.0.5-win-x64.exe`）或便携包（`OFPlayer-Community-26.0.5-win-x64.zip`）。以下为从源码自行构建的步骤。

### 环境要求

构建需要 **Windows**，工具链版本由仓库中的 `rust-toolchain.toml`、`global.json` 和项目工程文件固定。

| 工具 | 用途 |
| :--- | :--- |
| PowerShell 7 | 运行构建脚本 |
| Rustup | Rust 工具链，构建音乐内核、host 与工具进程 |
| .NET SDK | 构建纯原生 WinUI 客户端 |
| Visual Studio Build Tools | C++ x64 编译工具与 Windows SDK |

### 编译与运行

在仓库根目录打开 PowerShell 7，从当前源码依次构建 Rust 工作区与纯原生 WinUI 客户端（无需 Node.js / WebView2）：

```powershell
git clone https://github.com/Oakflat/OFPlayerCommunity.git
cd OFPlayerCommunity
./scripts/build.ps1 -Configuration Release
```

构建完成后运行：

```text
.artifacts/dotnet/OFPlayer.Community/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/OFPlayer.Community.exe
```

测试命令见 [开发说明](docs/development.md)，界面保留与排除的范围见 [界面与功能边界](docs/frontend-parity.md)。本仓不包含内部签名、商店提交或分发打包脚本。

## 数据与隐私

- **本机保存**：曲库、歌单、收藏、播放历史、歌词、字幕和媒体文件都保存在 `%LOCALAPPDATA%/ofplayer-community`。
- **旧版迁移**：首次启动时，若新目录不存在，可以从旧 `%LOCALAPPDATA%/ofplayer` 迁入本地曲库、歌单、收藏、历史、位置及封面。原数据库和媒体文件保留，已有 Community 数据不会被覆盖，账号、许可证、配对和远程连接凭据不会迁入。迁移前请退出旧 Tauri 客户端。
- **第三方媒体库**：WebDAV、Navidrome/Subsonic 的连接信息只保存在本机，请求直接发往你指定的服务器，不经过 OFPlayer 云服务。
- **活跃统计**：Community 包含必需的最小每日活跃统计，没有诊断页开关。统计不包含曲名、路径、媒体内容、账号或硬件标识，网络不可用不影响本地播放。

详见 [隐私说明](docs/privacy.md)。

## 致谢与初心

首先，感谢所有默默关注以及提供正反馈的朋友。正是因为大家的支持，才让我有持续推进这个项目的动力。

我一直认为，好的音乐能够极大地改变一个人，而好的载体同样重要。这也是制作 OFPlayer 的初衷——我希望音乐能跨越偏见、时间与空间，去传达创作者的想法；同时，我也希望通过 OFPlayer 传达自己的理念：**以干净漂亮的 UI 和深思熟虑的功能，为社区带来纯粹的体验。** 因此，我们的大部分代码将长期保持开源许可。

## Star 趋势

<div align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=oakflat/ofplayercommunity&type=Date&theme=dark">
  <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=oakflat/ofplayercommunity&type=Date">
  <img alt="OFPlayer Community 的 Star 增长曲线" src="https://api.star-history.com/svg?repos=oakflat/ofplayercommunity&type=Date" width="100%">
</picture>
<sub>数据来自 <a href="https://www.star-history.com/#Oakflat/OFPlayerCommunity&amp;Date">star-history.com</a></sub>
</div>

## 许可

| 组件 | 许可 |
| :--- | :--- |
| WinUI 客户端、测试、文档与构建配置 | [MIT](LICENSE-MIT) |
| Rust 内核与 host（`crates/`） | [Apache-2.0](LICENSE-APACHE) |
| 第三方源码 | 各自附带的许可 |

详见 [LICENSE](LICENSE)。

<br>

<div align="center">
<sub>感谢每一位聆听者 · <a href="#top">回到顶部</a></sub>
</div>
