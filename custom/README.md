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
