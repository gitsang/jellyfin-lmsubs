<!-- MarkdownTitleNumber auto -->

# jellyfin-lmsubs

[English](README.md) | 简体中文

Jellyfin 语音字幕插件：**ASR 语音转写 + LLM 字幕翻译**（OpenAI Compatible 接口）。

工作方式与 OpenSubtitles 完全一致：**内容先就绪 → 轨道后出现 → 用户最后选**。
在媒体的「编辑字幕」对话框里搜索，会出现原文/译文/双语三个条目，按需下载；
服务端转写一次共享，只翻译你下载的那种，
完成后字幕自动落盘并出现在所有客户端的字幕列表里。已完成的结果永久缓存，重复下载不再调 API。

## 1. 工作原理

```mermaid
flowchart TD
    subgraph WEB["Jellyfin Web / 客户端"]
        S1["编辑字幕<br/>选语言后搜索"]
        S2["点下载某个条目"]
        S3["设置页 Tasks 列表"]
    end

    S1 -->|"GET RemoteSearch/Subtitles/chi"| P1
    S2 -->|"POST RemoteSearch/Subtitles/subtitleId"| G1
    S3 -->|"GET /LmSubs/Tasks"| T1

    subgraph PLUGIN["LMSubs 插件"]
        P1["Search<br/>LmSubtitleProvider"]
        P1 --> R1{"MediaPath 能解析<br/>出 itemId 吗"}
        R1 -->|否| R1X["返回空列表"]
        R1 -->|是| R2["读共享 AsrSession<br/>与各任务状态"]
        R2 --> C1["3 个条目：Source /<br/>Translate / Bilingual"]
        C1 --> C2["Comment 三行：<br/>ASR 状态、Translate 状态、<br/>Target 语言"]

        G1["GetSubtitles"]
        G1 --> G2{"磁盘缓存命中吗"}
        G2 -->|是| G9["直接渲染返回<br/>零等待"]
        G2 -->|否| G3["EnsureRunning"]
        G3 --> G4["创建或复用任务<br/>source 或 bilingual"]
        G4 --> G5{"该影片已有<br/>AsrSession 吗"}
        G5 -->|"queued / running / done"| G6["复用会话"]
        G5 -->|"不存在或已失败"| G7["新建 AsrSession"]
        G6 --> G8["任务挂到会话上<br/>等待 Completion"]
        G7 --> G8

        T1["合并内存任务<br/>与磁盘缓存<br/>kind = asr 或 translate"]
    end

    subgraph ASR["AsrSession：每影片一次，全局串行闸门"]
        A1["ffprobe 取时长<br/>切 chunk，默认 600s"]
        A1 --> A2["下一个 chunk"]
        A2 --> A3["ffmpeg 抽<br/>16kHz 单声道 mp3"]
        A3 --> A4["POST /audio/transcriptions"]
        A4 --> A5{"返回带<br/>时间戳吗"}
        A5 -->|带| A6["用真实时间轴"]
        A5 -->|"只有纯文本"| A7["ffmpeg silencedetect<br/>找语音区间"]
        A7 --> A8["按字符比例映射到语音时间轴<br/>并吸附停顿边界"]
        A6 --> A9["Normalize：句末标点优先切分"]
        A8 --> A9
        A9 --> A10["AppendChunk<br/>Progress = n / N"]
        A10 --> A11["落盘 cues.source.json"]
        A11 --> A2
        A2 -->|全部 chunk 完成| A12["渲染 source.srt<br/>status = done"]
        A2 -->|"超时：重试 3 次"| A2
        A2 -->|"报错 / 用户取消"| A13["status = error / cancelled<br/>只留下 cues.source.json"]
    end

    subgraph TRANSLATE["翻译任务：每影片每语言一次"]
        B1["等下一个 chunk"]
        B1 --> B2["取新产出的 cues"]
        B2 --> B3["按 ContextSize<br/>token 预算组批"]
        B3 --> B4["POST /chat/completions"]
        B4 --> B5{"是可重试的失败吗<br/>超时、429/5xx、<br/>超长或内容审核"}
        B5 -->|"瞬时故障：退避重试 3 次"| B4
        B5 -->|"超长 / 审核拒绝：对半拆批"| B6["对半拆批重试"]
        B6 --> B4
        B5 -->|成功| B7["产出成对 cue：<br/>原文 + 译文"]
        B7 --> B8["落盘 cues.bi-lang.json<br/>每批一次"]
        B8 --> B1
        B1 -->|会话结束| B9["渲染 translated.bi-lang.srt<br/>status = done"]
    end

    subgraph OUT["落盘交付"]
        O1["Jellyfin TrySaveSubtitle<br/>字幕列表出现新轨"]
        O2["Source：纯原文"]
        O3["Translate：剥掉原文行"]
        O4["Bilingual：原文 + 译文"]
    end

    G7 --> A1
    G6 --> B1
    G8 --> B1
    A12 --> B9
    G9 --> O1
    B9 --> O1
    O1 --> O2
    O1 --> O3
    O1 --> O4
```

| 数据 | 写入时机 | 谁读取 | 对外显示 |
| --- | --- | --- | --- |
| `AsrSession.Progress` | 每个 chunk 完成 | 搜索、Tasks | `ASR (40%)` |
| `cues.source.json` | 每个 chunk 完成 | 下载、REST | 可下载，部分也算 |
| `source.srt` | 会话正常结束，或按需从 cues 渲染 | 搜索、下载 | `ASR (Completed)` |
| `cues.bi-<lang>.json` | 每批翻译完成（重试从这里续跑） | 翻译任务 | 不对外 |
| `translated.bi-<lang>.srt` | 翻译任务结束 | 搜索、下载 | `Translate (Completed)` |

因为 `source.srt` 可以按需从 cues 渲染，中途被打断的会话也会显示
`ASR (Partial N%)`，已转写的部分依然可以下载。

## 2. 设计说明与限制

- **全量生成，无实时**：字幕在整片处理完成后才出现（和 OpenSubtitles 下载字幕的体验一致）。
  一部电影通常需要几分钟，取决于 ASR/LLM 速度与分段设置。
- **下载请求会等待生成完成**：若反向代理超时（如 nginx 默认 60s）断开连接，
  后台任务不受影响继续跑；完成后字幕照样落盘注册，稍后刷新字幕列表即可看到。
- **重复点击会防抖**：已有一个下载请求在等待时，再点下载会立即返回提示而不是
  再挂一个保存请求，不会产生重复字幕轨。
- **失败会重试而不是从头再来**：超时或 5xx 会退避重试 3 次；供应商内容审核会
  对半拆批重试；翻译每批都会 checkpoint，重试时从最后落盘的行继续，不重复付费。
  已完成的转录（`source.srt`）会被复用，翻译失败不会触发第二次 ASR。
- **日志**：全部写入 Jellyfin 服务器日志。高级设置里有插件独立的 Log level，
  设为 Debug 可打印每个 ASR 分段和每批翻译的详细过程。
- **ASR 跨目标语言共享**：每个媒体只转写一次；再请求第二种语言时复用同一份原文
  （及其进度），只花翻译的钱。不同语言的翻译并行进行。
- 已完成的结果永久缓存：再次搜索下载直接返回缓存，不再调用 API。
  想强制重做用 REST `POST /LmSubs/Generate {restart:true}`。
- 无时间轴的 ASR 服务（只返回纯文本）也能用：文本按字符比例摊到该段的时间范围上——
  精度下降，但可用。
- 翻译使用编号 JSON 映射（`{"1":"..."}`），失败依次降级为编号行、逐条请求；不会丢行。
- 同一视频同时只跑一条管线；重复触发返回进行中的任务。
- API Key 明文存在插件配置 XML 中（与其他 Jellyfin 插件一致）——注意文件权限。
- 字幕落盘位置由 Jellyfin 库设置「随媒体保存字幕」决定（媒体目录或 internal metadata 目录），
  与 OpenSubtitles 下载的字幕完全相同。

## 3. 环境要求

- Jellyfin **10.11.x**（.NET 9）
- 服务端可用 `ffmpeg` / `ffprobe`（默认复用 Jellyfin 自带 jellyfin-ffmpeg）

## 4. 安装

### 4.1 安装配置

控制台 → 插件 → 存储库 → 添加：

```
https://raw.githubusercontent.com/gitsang/jellyfin-lmsubs/main/manifest.json
```

插件 → 目录 → **LMSubs** → 安装 → 重启 Jellyfin。

控制台 → 插件 → **LMSubs**：配置 API Key，Model 等。设置页还有 **Tasks** 任务列表
（运行中 + 已完成）：可停止运行中的任务，或删除已完成任务（仅删插件缓存，
已下载到媒体目录的字幕不受影响）。

### 4.2 使用

媒体详情页 → ⋮ 菜单 → **编辑字幕（Edit Subtitles）** → 选语言 → 搜索 →
出现三个条目，按需下载：

- **LM Subtitles - Source**：仅转写原文，不花翻译的钱
- **LM Subtitles - Translate**：仅译文
- **LM Subtitles - Bilingual**：原文 + 译文双语两行

三者共用同一次 ASR；译文和双语还共用**同一个翻译任务**——每种语言只翻译一次，
两个条目只是同一份数据的两种渲染。搜索时选的语言
**就是翻译目标语言**。条目描述显示模型/目标语言；**再次搜索可看进度**——运行中 `(40%)`，完成后 `(Completed)`。

生成完成后（几分钟），字幕出现在该媒体的字幕列表里，任意客户端选中即可。

## 5. REST API（可选；供脚本 / 调试 / 外部播放器）

所有接口挂在 `/LmSubs` 下（除字幕下载外需 `X-Emby-Token` 认证）：

| 方法 | 路径                                                          | 说明                                                          |
| ---- | ------------------------------------------------------------- | ------------------------------------------------------------- |
| POST | `/LmSubs/Generate`                                            | `{itemId, mode? (source\|translated\|bilingual), targetLanguage?, restart?}` |
| GET  | `/LmSubs/Status/{itemId}`                                     | 状态/进度（`queued/running/done/error/cancelled`）            |
| POST | `/LmSubs/Cancel/{itemId}`                                     | 取消                                                          |
| GET | `/LmSubs/Tasks`                                               | 全部任务：运行中 + 已完成（含重启后仅剩缓存的条目）        |
| DELETE | `/LmSubs/Tasks/{itemId}?lang=`                                | 停止任务并删缓存（省略 lang 删全部语言）；已下载字幕保留 |
| POST | `/LmSubs/Translate`                                           | `{itemId, targetLanguage?}` 仅翻译已缓存的原文                |
| GET  | `/LmSubs/Subtitles/{itemId}?mode=translated\|source&format=vtt\|srt` | 下载字幕（匿名）                                       |
| POST | `/LmSubs/Test`                                                | 两个端点的连通性测试                                          |

缓存位置：`<数据目录>/plugins/lmsubs/cache/<itemId>/`
（`cues.*.json` 为源数据；`translated.<语言>.srt` 为成品字幕；`source.srt` 为原始转写文本）。

## 6. 开发

```bash
dotnet build          # net9.0 + Jellyfin.Controller 10.11.5
dotnet test           # 解析 / 时间轴 / 翻译映射单元测试
./scripts/package.sh  # 打可安装的 zip
```

```
Jellyfin.Plugin.LmSubs/
├── Plugin.cs                    # 插件入口 + 配置页注册
├── PluginServiceRegistrator.cs  # DI 注册
├── Configuration/               # 配置模型、Provider 预设、配置页（html + ES module 控制器）
├── Api/LmSubsController.cs      # 可选 REST API
├── Providers/
│   └── LmSubtitleProvider.cs    # ISubtitleProvider：Search 候选 + GetSubtitles 全量生成
└── Services/
    ├── SubtitleService.cs       # 全量顺序管线 / 任务管理 / 完成信号
    ├── SubtitleStore.cs         # cues.json + 渲染 .srt 缓存
    ├── OpenAiClient.cs          # /audio/transcriptions + /chat/completions
    ├── AudioExtractor.cs        # ffmpeg 切分 / ffprobe 时长
    └── SubtitleText.cs          # SRT/VTT 解析生成、长段拆分
```

## 7. License

MIT
