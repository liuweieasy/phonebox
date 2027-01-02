# PhoneBox 中文定制补丁（小米3 副屏 + 飞牛 NAS）

本目录存放 Windows Agent 和 Android 手机端的定制源码/补丁脚本，配合仓库根目录的源码使用。
本仓库是非官方修改版，复刻自 [ersinkoc/phonebox](https://github.com/ersinkoc/phonebox)，遵循 MIT License。

## 一、Windows Agent 已包含的定制源码

以下文件已经直接改在 `agent/PhoneBox.Agent/` 中，跟随仓库主源码编译即可：

| 文件 | 作用 |
| --- | --- |
| `FeiniuConfig.cs` | 飞牛 fnOS 配置项（`feiniu`），默认关闭，不硬编码任何本机路径或密钥 |
| `FeiniuMonitor.cs` | 通过本机 OpenSSH 采集飞牛 CPU/内存/温度/网络/磁盘/Docker 状态，远程关机与容器启停 |
| `Config.cs` | 增加 `FeiniuConfig Feiniu` 配置项及归一化处理 |
| `Program.cs` | 注册 `FeiniuMonitor`，在 `/api/state` 返回 `feiniu`，并让 `POST /api/run/feiniu-shutdown` 支持带 `value` 启停容器（不带 `value` 仍为关机） |
| `widgets.json` | 将 `power-controls` 改为中文“关机”1×3 小组件，默认只显示关机按钮 |

飞牛配置示例（写入你自己的 `%APPDATA%\PhoneBox\config.json`，不要把真实配置提交到公开仓库）：

```json
"feiniu": {
  "name": "飞牛服务器",
  "enabled": true,
  "host": "192.168.1.100",
  "port": 22,
  "user": "root",
  "keyFile": "",
  "keyDir": "C:\\path\\to\\keys",
  "shutdownScript": "C:\\path\\to\\Shutdown-FNOS.ps1",
  "pollSeconds": 4
}
```

- `host` 填飞牛 NAS 的局域网 IP；`keyDir` 填保存免密 SSH 密钥的目录；`shutdownScript` 填远程关机脚本路径。
- 这些路径依据你自己的电脑环境填写，仓库源码只保留空默认值。

## 二、Android 手机端补丁（适配小米3 / WebView 88）

`custom/android/` 下的脚本用于对官方 APK 的 `assets/www` 打补丁：

| 文件 | 作用 |
| --- | --- |
| `gen_cq.py` | 扫描 CSS 的 `@container` 规则，生成供旧版 WebView 使用的 `pb-cq.js` 兼容层 |
| `patch_assets.py` | 向 `index.html` 引入 `pb-cq.js`/`pb-fixes.css`；美化右上角电源组件；让音乐卡片支持点击运行预设快捷键、音量条滑动不翻页 |
| `pb-cq-template.js` | 容器查询兼容层模板 |
| `pb-fixes.css` | WebView 88 的动画、布局、紧凑统计卡片、1×3 关机组件样式修复 |
| `sign_build.py` | 使用你自己的本地密钥重新签名 APK（不包含密钥，密钥需自己保管） |

另附 `custom/feiniu.html`：飞牛副屏页面的 HTML 源码，适合作为 PhoneBox 的网页/HTML 小组件内容使用，接口来自 `feiniu` 状态数据。

### 给官方 APK 打补丁的流程示例

1. 准备官方原版 APK，并解包到工作目录（例如用 apktool 或 zip 解压，保留 `AndroidManifest.xml` 等原始文件结构）。
2. 执行兼容层生成和资源补丁：

```powershell
python custom/android/gen_cq.py 解包目录/assets/www
python custom/android/patch_assets.py 解包目录/assets/www custom/android/pb-fixes.css
```

3. 重新打包并用本地签名：

```powershell
python custom/android/sign_build.py --orig 官方.apk --build 解包目录 --out 输出-自定义签名.apk --key-dir 你的签名密钥目录
```

注意：

- `sign_build.py` 首次运行会在你指定的 `--key-dir` 中生成新密钥，请立即备份；之后每次升级必须使用同一目录，否则无法覆盖安装。
- 不要把 `key.pem`、`cert.pem`、`cert.der`、`config.json`、SSH 私钥或备份文件提交到公开仓库。
- 手机端补丁依赖上游 `index.html` 和 `widgets/controls.js` 的代码结构；如果上游改版导致脚本提示找不到代码块，需要先对照新版文件调整 `patch_assets.py` 中的匹配文本。
- 本补丁基于上游 v0.13.11 的手机端代码制作，小米3 需使用系统自带的 WebView 88 环境验证。

## 三、上游同步方式

- `main` 分支保持和上游 `ersinkoc/phonebox` 同步（GitHub 网页 “Sync fork” 或 `git fetch upstream && git merge upstream/main`）。
- `custom` 分支承载本仓库的中文定制与补丁；上游更新后，把新的 `main` 合入 `custom`，再重新编译和验证定制功能。


## 四、小米3 音频桥（2027-01-01）

- 新增 `custom/audio.html`：PhoneBox 手机端“音频”页的自定义 HTML，提供手机麦克风开关、输出模式（电脑＋手机 / 仅手机耳机 / 仅电脑）、电平条与耳机状态显示；通过 `phonebox.run('audio-ctl', 值)` 调用 Agent。
- Windows Agent 新增/修改：`AudioBridge.cs`（root+tinycap 手机麦采集 → VB-Cable `CABLE Input`；Windows 端点静音/恢复；默认输出纠正；停止监听流）、`ControlDeck.cs`（`StopListening`、`SetDefaultAudioDevice`）、`Program.cs`（注册服务、`/api/state` 增加 `audioBridge`、`/api/run/audio-ctl`）。默认输出设备名、VB-Cable 端点名按 Windows 通用名称匹配，不含本机密钥或路径。
- 使用前需安装 VB-Audio Virtual Cable（`CABLE Input` / `CABLE Output`）；在 `config.json` 的 `pages` 中增加 `id="audio"` 页面（`pc-listen` + `html` 组件），并在 `shortcuts` 中增加 `audio-ctl` 占位快捷键，自定义 HTML 的 `phonebox.run` 才会被转发。详细步骤见本机 `音频助手/音频功能说明.md`（未纳入仓库）。
- 注意：上游 `phoneMic` 要求 Android 11+，小米3 为 Android 7.1.2，因此使用本目录的 `AudioBridge` 方案，且 `phoneMic.enabled` 保持关闭；3.5mm 带麦耳机路由需实物验证。


## 五、音乐卡片点击打开软件与音量条优化（2027-01-02）

- 音乐卡片（`media` 小组件）新增选项 `openShortcut`（`type: "shortcut"`，默认空）：在 `config.json` 的对应媒体卡片 `options` 中填入快捷键 `id`（本机填 `"spotify"`，即快捷键“Spotify 音乐”）。点击卡片封面、歌名或空白区域时调用 `POST /api/run/{id}`，与点击快捷键效果一致；播放/切歌/进度条/音量/静音/切播放器按钮保持原功能不变。
- 没有媒体播放时，卡片标题会显示“点击打开 <快捷键名称>”，副标题“轻触卡片启动电脑端软件”；点击成功提示“已打开 <快捷键名称>”。
- 音量条：在 `custom/android/pb-fixes.css` 中把 `.w-media .vol-guard` 的 `touch-action` 改为 `none`，触摸拖动/快速横滑音量条只调音量，不再被翻页手势抢走；手机上 250ms 快速滑动实测音量 9→61 且页面留在首页。
- Android 补丁入口：`custom/android/patch_assets.py` 的 `patch_media_card()` 会为官方 `widgets/basic.js` 写入上述点击逻辑（找不到代码块会报错退出）；`custom/android/pb-fixes.css` 提供样式。APK 重新打包仍使用 `custom/android/gen_cq.py` + `patch_assets.py` + `sign_build.py`。
- Windows 端 `agent/PhoneBox.Agent/widgets.json` 已给 `media` 小组件增加 `openShortcut` 选项定义（本机已同步到 `%LOCALAPPDATA%\PhoneBox\app\widgets.json`）。


## 六、小米3 听电脑声音卡顿优化（2027-01-02）

- 现象：小米3（Tegra 4 / Android 7.1.2 / WebView 88）开启“电脑声音传到手机”后明显卡顿。实测原因：Windows 回环默认发送 48 kHz / 立体声 / float32、每 10 ms 一包（100 包/秒、每包 5120 字符 base64、约 512 KB/s JSON），旧 WebView 每秒 100 次 `JSON.parse` + `atob` + 逐样本 `DataView` 解码 + 创建 AudioBuffer 占用大量主线程 CPU。
- Windows Agent：新增 `ListenCompact.cs`；`ControlDeck.Listen()` 增加可选参数 `compact`，`Program.cs` 的 `/api/controls/listen` 在查询参数 `compact=1` 时启用：把 48 kHz float32 立体声相邻两帧平均降采样为 24 kHz / 16-bit PCM 立体声，并合并成 50 ms 一包（每包 4800 字节 PCM / 6400 字符 base64，约 20 包/秒、约 150 KB/s JSON）。未带 `compact=1` 的客户端仍保持原格式原逻辑。
- 手机端：`custom/android/patch_assets.py` 新增 `patch_listen_perf()`：请求 `/controls/listen?...&compact=1`；把 PCM 小包按约 50 ms 合并后用 `Uint8Array`/`Int16Array`/`Float32Array` 直接拷贝解码，每 50 ms 只创建一个 AudioBufferSource。老版本 Agent 不认识 `compact=1` 时会忽略该参数，手机端合并逻辑仍兼容原 48 kHz float32 流。
- 真机实测（小米3，100 Hz ticks / 单核占比）：空闲约 19.6%；收听并播放 440 Hz 测试音时约 32.6%（新增开销约 13% 单核）。优化前同机同类测试约 77% 单核（线程采样峰值 148%，未优化原版约 299%）。流实测 20.3 包/秒、6400 字符/包、约 150 KB/s，原为 100 包/秒、5120 字符/包、约 512 KB/s。
- 备份：Agent `PhoneBoxAgent.exe.before-listencompact-20270102.bak`；APK `PhoneBox-0.13.11-mi3-signed.apk`（5,062,924 字节）；手机端原始 controls.js 备份 `apk_work/build_apk/assets/www/widgets/controls.js.before-listenperf-20270102.bak`。注意：只升级手机 APK 不会失效；若升级官方 Windows Agent 覆盖了 exe，需要把 `ListenCompact.cs`、`ControlDeck.cs` 的 `compact` 参数和 `Program.cs` 的 `compact=1` 读取重新合入并重编译，否则流会回到 48 kHz float32（手机仍可播放，但卡顿会回来）。


## 七、小米3 听电脑声音防卡 v2（2027-01-02，pb-listen-jitter-v2）

- 背景：v1 把流降到 24k/16bit/50ms 后 CPU 已降下来，但小米3 通过 Wi-Fi 收听仍会明显断音/卡顿。原因是手机端每个 50ms 包只提前 60ms 排程，Wi-Fi 抖动或旧机主线程一次超过 60ms 的停顿就会让下一包错过播放时刻；同时 WebAudio 默认低延迟输出，抗欠载能力弱。
- Windows Agent：`ListenCompact.cs` 改为 **100ms 一包**（2400 帧，24000Hz / 2 声道 / 16bit PCM；约 10 包/秒、12800 字符 base64/包、约 150KB/s）；`ControlDeck.Native.cs` 的 WASAPI 回环采集队列从 12 包（约 120ms）加大到 48 包（约 480ms），避免向手机写流短暂阻塞时丢采集包。`Program.cs` 的 `compact=1` 接口保持兼容。
- 手机端：`custom/android/patch_assets.py` 的 `patch_listen_perf()` 升级为 `pb-listen-jitter-v2`：向 Agent 请求 `&compact=1`；WebAudio 固定 `latencyHint: 'playback'`（不支持时回退默认构造）；每段 PCM 排程前预留 **0.18 秒**抖动缓冲，检测到欠载时自动加 0.07 秒（最多 0.6 秒）；积压超过 1.2 秒才丢包。合并阈值仍保持 50ms，因此新 Agent 的 100ms 包一包一播，旧 Agent 的 50ms/10ms 流也兼容。
- 电脑端实测：`/api/controls/listen?widget=audio/audio-listen&compact=1` 输出约 10.3 包/秒、12800 字符/包、格式 `24000/2/16/Pcm`、约 152KB/s。
- 配置：`config.json` 中 `audio/audio-listen` 小组件的 `autoResume` 设为 `true`（备份 `config.json.before-audio-autoresume-20270102.bak`），Wi-Fi 短暂断流后会自动重连；`keepPlaying` 保持 `true`。
- 文件与回滚：新 Agent 已替换 `%LOCALAPPDATA%\PhoneBox\app\PhoneBoxAgent.exe`（备份 `PhoneBoxAgent.exe.before-listenjitter-20270102.bak`）；新 APK 为 `D:\dev\phonebox\小米3改造\apk_work\PhoneBox-0.13.11-mi3-signed.apk`（5,063,469 字节，备份 `PhoneBox-0.13.11-mi3-signed.before-listenjitter-20270102.apk`）。**手机端已通过无线 ADB（192.168.10.70:5555）用 `adb install -r` 覆盖安装并重启 PhoneBox；回读手机内 base.apk 确认 controls.js 含 `pb-listen-jitter-v2` 和 `listenPlayer.lead = 0.18`。** 旧手机端也可播 100ms 包（会立即 flush），但仍有 60ms 排程余量不足的问题。
