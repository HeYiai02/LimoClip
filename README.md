<div align="center">

# LimoClip

**多平台直播监控墙 · 弹幕高能打点 · 全程录制 · 双波形剪辑与语音转写工作台**

[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg)](#快速开始)
[![Latest Release](https://img.shields.io/github/v/release/heyiai02/LimoClip?include_prereleases&label=Release&color=22c55e)](https://github.com/heyiai02/LimoClip/releases)

[🌐 产品主页](https://heyiai02.github.io/LimoClip/) · [⬇️ 下载绿色版](https://github.com/heyiai02/LimoClip/releases/latest) · [🎙 免费语音转写配置](#免费语音转写asr配置) · [🐛 反馈问题](https://github.com/heyiai02/LimoClip/issues)

</div>

---

LimoClip 是一款面向 Windows 桌面端的开源直播工具（基于 .NET + Avalonia + `libmpv` + FFmpeg），专为**多路同屏盯播、全程留档以及快速筛出高能切片**设计：

* **多屏监控工作区**：`libmpv` 硬件解码、按路数自动适配与分割线自由拖拽调大小、窗口方案保存与切换、焦点放大、高度自适应画质与丢帧自动降级。
* **实时弹幕与 B站独轮车过滤**：跨平台本地屏蔽词库、仅针对 B站单用户的独轮车自动拦截（豁免 $\le 6$ 字短情绪词）、滑动窗口弹幕高能实时打点。
* **独立全程录制中心**：与监控工作区彻底解耦，直录抗断电 `.mkv` 原画与同名伴随 `.jsonl` 弹幕，支持开播自动起录与异常断流自动分段。
* **双波形剪辑台 + 云端语音转写**：音频波形与弹幕密度热力曲线叠加展示，一键跳转高能区间、云端 ASR 语音转文字预览，支持秒级无损无弹幕版与硬件加速烧录弹幕版双版导出 `.mp4`。
* **自定义清流（直链）**：直接粘贴 HLS / FLV / TS / MPD / RTMP / RTSP / SRT 直链（含无后缀 CDN Token 链接）即可像本地播放器一样观看与录制，支持自定义 Referer / User-Agent 绕过防盗链；清流无弹幕，其余录制/剪辑/ASR 能力复用。

---

## 界面预览

> 以下为实机运行截图（Windows 11、1920×1080 原画录制界面），产品页 <https://heyiai02.github.io/LimoClip/> 同步展示。

| 多屏监控工作区 | 独立录制中心 | 双波形剪辑台 + 语音转写 |
| :---: | :---: | :---: |
| ![多屏监控工作区](docs/images/monitor.webp) | ![独立录制中心](docs/images/recording.webp) | ![双波形剪辑台](docs/images/studio.webp) |

---

## 项目架构

<p align="center">
  <a href="https://heyiai02.github.io/LimoClip/architecture.html">
    <img src="docs/images/architecture.svg" alt="LimoClip 系统架构图（点击查看可交互版本）" width="100%">
  </a>
</p>

> 上图为项目架构总览（使用 [Archify](https://github.com/tt-a1i/archify) 生成）：从桌面壳、监控工作区、libmpv 播放、弹幕引擎、平台插件层，到录制/剪辑/ASR 与本地数据层的完整链路。点击图片打开**可交互版本**（节点聚焦、上下游追踪、路径高亮、明暗主题切换），各模块的具体实现方式见 [ARCHITECTURE.md](ARCHITECTURE.md)。
>
> 架构图源 IR 保存在 [`docs/architecture.source.json`](docs/architecture.source.json)（Archify 3.3.0 源文件，`meta.output` 指向 `docs/architecture.html`）。更新时需使用 Archify 3.3.0 从该源重新生成，产物保持单文件自包含（内联资源），无需拆分 viewer 脚本或样式。

---

## 平台支持状态

| 平台 | 视频拉流 | 实时弹幕 | 账号登录 (WebView2) | 状态 |
| :--- | :---: | :---: | :---: | :--- |
| **Bilibili（B站）** | ✅ 原生直连 | ✅ WebSocket + 独轮车过滤 | ✅ 解锁原画与真实 UID | **已支持** |
| **Twitch** | ✅ 原生 GQL + Usher（去广告 embed）／`yt-dlp` 兜底 | ✅ IRC WebSocket | ✅ 可选绑定 | **已支持** |
| **YouTube** | ✅ `yt-dlp` 解析（含分离音轨合并） | ✅ InnerTube 实时弹幕 | ✅ 内置插件 + Cookie 注入 | **已支持**（V0.5-B） |
| **虎牙（Huya）** | ✅ 移动端接口 FLV + Cookie 注入（HS 优先线路、多档 ratio） | ✅ wsapi Tars 弹幕协议 | ✅ 登录 Cookie 参与拉流与弹幕 | **已支持**（V0.5-C／V0.5-D） |
| **斗鱼** | ✅ getH5Play 签名拉流（Jint 执行 `ub98484234`）+ Cookie 注入 | ✅ STT 弹幕（`danmuproxy:8601`） | ✅ 登录 Cookie 参与拉流 | **已支持**（V0.5-C／V0.5-D） |
| **抖音** | ✅ enter API 拉流（ttwid + Cookie） | ✅ Protobuf PushFrame 弹幕（`sign.js` 签名 + 自动 ack） | ✅ 登录 Cookie 参与拉流与弹幕 | **已支持**（V0.5-C／V0.5-D） |
| **自定义清流** | ✅ 直链交给 libmpv/FFmpeg（HLS/FLV/TS/MPD/RTMP/RTSP/SRT、Token 直链） | —（无弹幕源） | —（可选 Referer/UA 请求头） | **已支持**（V0.6-A） |

> 注：虎牙 CDN 对海外 / 非大陆网络有拉流限制（实测窗口约 0.5~5 秒即被服务端断开），国内网络下可正常播放/录制。斗鱼与抖音不受此限制。斗鱼 CDN 的 HTTPS 需要随包 CA（应用已内置，仅对 https 输入生效）；抖音匿名拉流地址为 http，不需要 CA。抖音弹幕签名依赖第三方 `sign.js`（AGPL-3.0，不随仓库分发）：插件会在首次使用时自动下载并缓存到 `%LocalAppData%/LiveMonitor/cache/douyin/sign.js`，也可用环境变量 `LIMOCLIP_DOUYIN_SIGN_JS` 指定本地文件。

---

## 近期版本亮点（V0.5–V0.8.1）

* **V0.8.1 · 运行期资源优化、复核补丁与工程收敛**：音频电平表改用 `libmpv` `af-metadata` 进程内直读，消除运行期 `meter-*.txt` 临时文件高频读写；GPU 指标切换为单个常驻 `nvidia-smi --loop-ms=2000` 流式子进程（`ProcessJobGuard` 托管 + 无卡立即熔断）；`WorkspacePlayerManager` 新增 25 秒 `RoomStatus` 缓存并支持过期流透明失效重拉，主库轮询自动跳过正在播放或后台录制的直播间；剪辑台双波形复用内存已换算弹幕、纳入伴随 `.jsonl` 缓存指纹、限制 `.wf.json`/`.asr.json` 缓存上限 200 份，并为时间轴刻度/波形/弹幕曲线引入 `StreamGeometry` 静态层缓存；SQLite 建表迁移合并为单事务并启用 WAL `synchronous=NORMAL`，启动阶段自动清理超过 30 天的未绑定散落高能记录，独轮车拦截用户集改为有界 FIFO 计数；完成 `8788aaf..v0.8.0` 全量复核 14 项边界竞态与 6 平台过期 Cookie 跨层匿名降级补齐，归档 `Desktop/ViewModels/` 四组领域子目录并抽离 `WorkspaceFocusMuteCoordinator`。自动化测试 3436 → 3488 全绿（`Desktop.Tests` 耗时由 123s 降至 23s）。
* **V0.8.0 · 稳定性全面加固、多路并发起播与焦点退出追实时**：完成全仓深度 Code Review 29 项缺陷修复（剪辑台刷新/切场次防覆盖与边录边剪初期选区自动展开、录制启停/分片首帧时间轴对齐与跳段弹幕空档过滤、播放器代际加载保护与音频电平/事件释放卫生、自由画布防重入与全局静音改按房间索引、剪辑台 Tunnel 快捷键修饰键过滤）；修复 B 站及多平台过期 Cookie 未自动降级匿名导致的弹幕/拉流中断；监控工作区切方案与自由画布恢复改为多路并发起播（按在启路数下限选档）；退出焦点全屏按停留时长分级并发追回实时画面（`<5s` 直接恢复、`5–60s` 并发复拉、`≥60s` 并发完整刷新，用户手动暂停窗格保持暂停）。自动化测试 3303 → 3459 全绿。
* **V0.7.9 · 焦点全屏弹幕掉帧根治**：v0.7.8 只隐藏了后台工作区的 Avalonia 宿主与弹幕推送，但各窗格 mpv 仍在以 60fps 解码渲染，与焦点浮层争 GPU/合成器，实测焦点模式弹幕只有 43~49fps。现在进入焦点全屏时会暂停所有后台窗格播放器（仅保留焦点浮层解码），退出时恢复进入前的播放状态、用户手动暂停的窗格保持暂停；实测焦点弹幕恢复到 60~63fps，并补了两条视图模型级回归用例。自动化测试 3301 → 3303 全绿。
* **V0.7.8 · 全屏弹幕修复与回归保障**：修复双击窗格进入焦点全屏后弹幕卡顿的问题——此前焦点浮层盖住工作区时，后台窗格仍在完整渲染并接收弹幕，与浮层抢合成器帧；现在焦点态会隐藏 Dock/自由画布、清空并暂停向窗格推送弹幕，退出后自动恢复。同时把这类渲染不变式补成视图模型级单测，并新增按改动面的回归冒烟清单与 PR 模板勾选项，避免每次改动都要人工全量重检。自动化测试 3292 → 3301 全绿。
* **V0.7.7 · 剪辑音量、自适应画质与立项池收尾**：剪辑台本地预览新增静音按钮与 0~100 音量滑杆（独立于直播窗格的全局音量）；多路直播不再一律压到 15fps——默认保持源帧率，仅当 GPU 利用率/解码占用持续偏高时先压帧率、再降一档画质，负载回落约 30 秒后自动恢复；修复退出自由布局后残留播放器出声（双声）、启用自动录制后长时间显示「待开播」（现在启用即探测开播）、回放中无法进入边录边剪（自动录制未起录的连带问题）；完成行动清单独立立项池：异常分片预检与尾部降级重试、录制中心「重试合并」恢复孤儿分片、多分片合并时间轴映射 sidecar（弹幕/高光偏移自动换算）；Avalonia 11.3 拖放 API 迁移。自动化测试 3190 → 3292 全绿。
* **V0.7.6 · 切方案闪退修复**：修复切换布局方案时的概率性闪退（同一播放器控件被 Dock 与自由画布两个宿主争用，只有「窗格集合一致」的切换会命中，所以此前后台偶发）。现在方案加载进入自由布局前会先由视图切换宿主、解绑旧播放器并清空画布，再翻转模式；新增宿主切换顺序回归测试，自动化测试 3190 全绿。
* **V0.7.5 · 直播进度条与全屏沉浸**：直播源的进度条现在固定在最新位置（参照 PotPlayer 行为），不再随每 0.5 秒的探测值抖动，向左拖动即可回看，追回直播边缘后自动重新固定；双击窗格进入焦点模式或按 F11 进入桌面全屏后，鼠标静止 2.5 秒自动隐藏底部控制条，移动鼠标即恢复。内部继续完成平台解析层抽离、桌面状态文案单源化与测试加固，自动化测试由 1351 增至 3186；界面与操作保持兼容。
* **V0.7.4 · 稳定性与工程加固**：修复抖音弹幕心跳异常时静默断线、不再重连的问题；修复合法的「录制刚启动、录制器尚未就绪」窗口内点击停止会导致会话被重新置为「录制中」并残留录制进程的问题（启停已串行化、收尾只发生一次）。内部完成录制核心、主窗口、设置页、播放器句柄等模块的一轮拆分整理，自动化测试由 998 增至 1351；界面与操作保持不变。
* **V0.7.3 · 播放器回放进度条**：对自带回放能力的源（HTTP Range 直链、HLS 点播、带 DVR 窗口的清流等），窗格底部会出现可拖动的进度条与「当前时间 / 总时长」，直接拖动即可回看；纯直播流（RTMP / RTSP / FLV / HLS-Live）不显示进度条、播放行为不变；切换画质、重连/停止或隐藏控制条时自动收起。
* **V0.7.2 · 自由布局切换修复**：修复自由布局下点「一键自适应」偶发闪退、「主副屏布局」点击无效果的问题——切回平铺布局前先由视图把宿主切回 Dock、重建布局后再起播。
* **V0.7.2 · 小窗格交互修复**：修复自由布局中拖入的较小窗格左键拖动/双击与右键菜单全部作用到背景大窗的问题（新窗格与背景大窗层级打平导致命中错位）；新窗格落位后立即置顶，旧布局层级自动归一化。
* **V0.7.2 · 切回自适应自动加载**：修复从自由布局切回「一键自适应」后直播间不自动加载的问题（退出自由布局会解绑播放器，此前走了「只归位比例」的快路径）；恢复自定义比例同样会重新起播。
* **V0.7.1 · 边录边剪**：录制尚未结束即可在剪辑台打开「🔴 录制中」场次，对已落盘部分预览、定位与选区；安全可剪上界实时推进，增量波形与增量弹幕持续追加，`F5`（或「同步最新进度」）立即刷新，录制结束自动切换为完整 MKV，无需等录完再剪。
* **V0.7.1 · ASR 逐句跳转**：纯文本识别结果按标点自动拆句并分配时间戳，点击任意一句即可跳转到对应画面；旧缓存自动补拆，无需重新转写。
* **V0.7.1 · 录制目标排序**：录制中心按「正在录制 → 直播中 → 未开播」优先排序，开录/查看进度不用再翻列表。
* **V0.7.1 · 稳定性与观感修复**：修复自适应/主副屏布局下移出房间后白屏并闪退的问题；桌面全屏四周不再残留工作区底色；窗格底栏不再重复主播名；表情弹幕默认恢复为图片并修复协议相对地址导致的整场回退文本；移除右上角健康角标、修复自由布局全屏下控制条不自动隐藏；弹幕渲染改由合成器 vsync 驱动，减少掉帧与空转。

* **V0.7.0 · 程序更名与仓库清理**：主程序输出更名 `LimoClip.exe`（原 `LiveMonitor.Desktop.exe`），窗口/任务栏/安装包图标与产品页浏览器图标统一为 LimoClip logo；同步移除 `spikes/` 原型项目与旧版 HTML 原型页，仓库更轻。
* **V0.7.0 · 自由画布布局**：监控工作区新增「自由布局」模式——窗格可任意拖动/八方向缩放/重叠，8px 磁吸对齐、Shift 锁 16:9、`Ctrl` 临时关磁吸；右键可置顶画中画（Pin）、锁定位置、置顶/置底、贴合 16:9；顶栏「画中画预设」一键生成导播台式布局；自由布局以归一化 JSON v2 保存进方案，重启与方案切换自动恢复，旧平铺方案自动迁移。拖动时显示蓝色落位框与尺寸/吸附 HUD，`Esc` 可取消本次拖动；支持从左侧直播间列表直接拖拽放入工作区任意位置；移出窗格后不再残留空窗格。
* **V0.7.0 · 播放器控制增强**：窗格底部新增「暂停/继续」与「刷新播放」按钮——暂停即时冻结画面（同步 mpv 状态与图标），刷新会清空重连退避并立即重新获取直播地址起播；窄窗格下控制条自适应收缩。
* **V0.6.0 · 全新 UI 设计系统**：统一设计变量与线性矢量大图标；一体化顶栏 + 窗格底部控制栏改版；设置窗改为左侧纵向导航 + 分组卡片；录制中心与剪辑台按新设计重排（波形/弹幕热力升级）；新增空状态引导与右下角 Toast，全部界面截图同步更新。
* **V0.6.0 · 自定义清流（直链）**：支持直接粘贴 HLS/FLV/TS/MPD/RTMP/RTSP/SRT 直链或无后缀 Token 链接观看与录制；可编辑播放地址（换 Token 不丢槽位）与 Referer/UA 请求头；清流无弹幕、不参与自动录制轮询，其余录制/剪辑/ASR 能力完全复用。

* **V0.5-A · 云端语音转写**：剪辑台接入 OpenAI 兼容 ASR 接口，内置硅基流动 / SiliconFlow / Groq / 自定义四套预设，API Key 本地 DPAPI 加密、结果自动缓存。
* **V0.5-B · 平台插件底座 + YouTube**：`IPlatformPlugin` + Ed25519 验签插件热更新；YouTube 支持 yt-dlp 拉流（含分离音轨）与 InnerTube 实时弹幕。
* **V0.5-C · 虎牙 / 斗鱼 / 抖音**：三平台原生拉流与弹幕协议全部内置，六平台同屏监控。
* **V0.5-D · 六平台账号登录**：B站 / Twitch / YouTube / 虎牙 / 斗鱼 / 抖音 均可在「账号与设置」内通过 WebView2 登录，Cookie 加密保存并注入拉流/弹幕请求。
* **V0.5-E/F · 虎牙断流修复**：拉流改走 HS 稳定线路 + 多档 `ratio` 画质；录制改为**分段录制 + 停止时合并去重**，解决 CDN 单连接 3~17 秒断开导致的录制损坏。
* **V0.5-G · 界面与布局**：左侧分组自动换行滚动、桌面级全屏（F11 / Esc）、「主副屏」非对称布局；Twitch 去广告三层降级（代理模板 → 原生 GQL+Usher → yt-dlp 兜底）。
* **V0.5-H · 沉浸模式 + Twitch embed**：桌面全屏/焦点模式下鼠标空闲 2.5 秒自动隐藏顶部提示与窗格控制条；Twitch 原生通道固定 `embed` 播放参数，规避直播流内插播广告。

---

## 平台插件与热更新（V0.5-B）

- **内置平台**：B站（原生直连 + 独轮车过滤）、Twitch（yt-dlp + IRC 弹幕）、YouTube（yt-dlp 状态解析 + InnerTube 实时弹幕）、虎牙（移动端拉流接口 + wsapi Tars 弹幕）、斗鱼（getH5Play 签名拉流 + STT 弹幕）、抖音（enter API 拉流 + Protobuf 弹幕）均已内置可用。
- **平台插件**：`IPlatformPlugin` + `providers-manifest.json` + Ed25519 签名验签；插件 DLL 放入 `%LocalAppData%\LiveMonitor\plugins\{pluginId}\` 即可加载，签名校验失败或版本低于内置时自动回退内置实现。
- **更新入口**：软件「账号与设置 → 组件与插件更新」可检查/更新 `yt-dlp`，以及检查/下载/安装平台插件（无活跃录制时立即生效，否则下次启动生效）。
- **插件清单**：仓库 `plugins/providers-manifest.json`（当前为空数组，表示暂无已发布插件更新，检查结果显示「已是最新」）；签名与打包工具见 `scripts/PluginSigner`、`scripts/sign-plugin.ps1`、`scripts/build-plugins.ps1` 与 `plugins/README.md`。

---

## 快速开始

### 1. 下载即用（推荐普通用户）

1. 前往 [GitHub Releases](https://github.com/heyiai02/LimoClip/releases) 下载最新的 `LimoClip-*-win-x64.zip`。
2. 解压至任意**非系统保护目录**（例如 `D:\Tools\LimoClip\`），双击运行 `LimoClip.exe`。
3. **关于 Windows SmartScreen 提示**：由于开源个人项目未购买商业代码签名证书，首次运行可能弹出“Windows 已保护你的电脑”，点击 **「更多信息」→「仍要运行」** 即可。

### 2. 三步上手工作流

1. **添加直播间**：在左侧主库点击 `+ 添加`，粘贴 B站、Twitch、YouTube、虎牙、斗鱼或抖音直播间链接；也可直接粘贴 HLS/FLV/RTMP/RTSP/SRT 等**自定义清流直链**（会提示「作为自定义清流添加」，可填写 Referer/User-Agent）。建议在右上角「账号与设置」中通过内置窗口登录平台账号——B站登录可解锁原画画质并启用完整的独轮车单用户识别，其余平台登录后 Cookie 会参与拉流与弹幕请求。
2. **开启录制**：切到顶部 **「录制中心」**，设置保存目录（支持本地硬盘或已映射的 NAS 盘符），勾选需要自动录制的主播或手动开录。
3. **快速出片**：录播完成后点击 **「去剪辑」** 进入剪辑台，沿着弹幕热力波峰与高能打点定位片段，点击「转写」看文字确认内容，一键导出无弹幕版（秒切无损）或有弹幕版 `.mp4`。

---

## 免费语音转写（ASR）配置

LimoClip 剪辑台支持调用任意兼容 OpenAI `/v1/audio/transcriptions` 协议的云端接口对高能片段进行语音转文字，API Key 经 Windows DPAPI 加密存储在本地，且结果会自动缓存避免重复消耗额度。

在软件右上角 **「账号与设置 → 语音识别（ASR）」** 中直接选择以下内置预设并填入个人 API Key 即可：

| 推荐服务商 | 适用场景 | 推荐模型 | 说明 |
| :--- | :--- | :--- | :--- |
| **硅基流动（国内版）** | 大陆直连、中文首选 | `FunAudioLLM/SenseVoiceSmall` | 注册即有免费额度，中英混说直播口语识别准确率高 |
| **SiliconFlow（国际版）** | 海外直连、中文场景 | `FunAudioLLM/SenseVoiceSmall` | 海外节点，邮箱注册即可使用 |
| **Groq** | 海外 / 英语日语首选 | `whisper-large-v3-turbo` | 免费额度充裕、速度极快，支持分段时间戳点击跳转 |
| **自定义兼容接口** | 进阶用户 / 自建服务 | 自填 | 兼容 OpenAI、One-API、自建 Faster-Whisper 等 |

---

## 开发者构建与打包

环境要求：Windows 10/11 x64、[.NET SDK](https://dotnet.microsoft.com/download)（与 `global.json` 一致）。

```powershell
# 1. 拉取运行所需的外部二进制（libmpv / ffmpeg / yt-dlp）
powershell -ExecutionPolicy Bypass -File .\scripts\fetch-tools.ps1

# 2. 编译并运行测试
dotnet build LiveMonitor.sln
dotnet test LiveMonitor.sln

# 3. 启动桌面端
dotnet run --project src/LiveMonitor.Desktop/LiveMonitor.Desktop.csproj

# 4. 打包免环境绿色版 Release ZIP（输出至 artifacts/）
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Version v0.5.0
```

> 项目架构与各模块实现方式见根目录 `ARCHITECTURE.md`；历史阶段设计文档已归档到根目录 `archive/`，仅用于追溯。

---

## 开源协议与致谢

本项目基于 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 开源。

感谢以下优秀的开源项目：
* [Avalonia UI](https://avaloniaui.net/) / [Semi.Avalonia](https://github.com/irihitech/Semi.Avalonia) / [Dock.Avalonia](https://github.com/wieslawsoltes/Dock)
* [mpv / libmpv](https://mpv.io/) & [LibMpv.Avalonia](https://github.com/jmacato/LibMpv)
* [FFmpeg](https://ffmpeg.org/) & [yt-dlp](https://github.com/yt-dlp/yt-dlp)