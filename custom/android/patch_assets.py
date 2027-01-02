#!/usr/bin/env python3
"""给 PhoneBox 手机端的 www 目录打上小米3（WebView 88）定制补丁。

用法：
    python patch_assets.py <www目录> [pb-fixes.css 路径]

例如先把官方 APK 解包，再对其 assets/www 执行本脚本，然后重新签名。
脚本不会包含任何签名密钥或本地配置。
"""
import os
import shutil
import sys


def patch_media_card(www):
    """Music card: tap card/title/cover runs the linked shortcut; volume drag no longer turns the page."""
    p = os.path.join(www, "widgets", "basic.js")
    s = open(p, encoding="utf-8").read()
    if "media-openable" in s:
        return
    anchors = [
        "const source = ['auto', 'auto-phone', 'phone', 'pc'].includes(o.source) ? o.source : 'auto';",
        "showTitle(t('w.nothingPlaying'));",
        "setText(q('.m-artist'), t('w.pressToResume'));",
        "showTitle(m.idle ? t('w.nothingPlaying') : (m.title || tp('Unknown track')));",
        "setText(q('.m-artist'), m.idle ? t('w.pressToResume') : ([m.artist, m.album].filter(Boolean).join(' · ') || '—'));",
        "q('.mute').addEventListener('click', async () => {",
    ]
    for a in anchors:
        if s.count(a) != 1:
            raise SystemExit("basic.js 中找不到唯一的媒体卡片代码块（%d）：%s" % (s.count(a), a[:40]))

    a = anchors[0]
    add = a + """
    // 定制：点击卡片空白、封面或标题区域，运行预设快捷键（例如打开电脑端音乐软件）
    const openShortcut = typeof o.openShortcut === 'string' ? o.openShortcut.trim() : '';
    const openShortcutName = () => (((cfg && cfg.shortcuts) || []).find((s) => s.id === openShortcut) || {}).label || '音乐软件';
    box.classList.toggle('media-openable', !!openShortcut);"""
    s = s.replace(a, add, 1)

    s = s.replace(anchors[1], "showTitle(openShortcut ? '点击打开 ' + openShortcutName() : t('w.nothingPlaying'));", 1)
    s = s.replace(anchors[2], "setText(q('.m-artist'), openShortcut ? '轻触卡片启动电脑端软件' : t('w.pressToResume'));", 1)
    s = s.replace(anchors[3], "showTitle(m.idle ? (openShortcut ? '点击打开 ' + openShortcutName() : t('w.nothingPlaying')) : (m.title || tp('Unknown track')));", 1)
    s = s.replace(anchors[4], "setText(q('.m-artist'), m.idle ? (openShortcut ? '轻触卡片启动电脑端软件' : t('w.pressToResume')) : ([m.artist, m.album].filter(Boolean).join(' · ') || '—'));", 1)

    handler = """    // 定制：点卡片（封面、歌名或空白处）运行预设快捷键；按钮、进度条、音量条、切歌区保持原功能
    let openShortcutTimer = 0;
    box.addEventListener('click', async (e) => {
      if (!openShortcut || online === false) return;
      if (e.target.closest('button, a, input, select, textarea, [role="button"], [role="slider"], .bar, .vol, .m-progress, .m-controls, .m-head-actions, .offline-msg, .m-phone-players')) return;
      const sw = resolved(), m = sw.media;
      if (switching || onPhoneSide(sw, m)) return;
      e.stopPropagation();
      haptic();
      box.classList.remove('opening');
      void box.offsetWidth;
      box.classList.add('opening');
      clearTimeout(openShortcutTimer);
      openShortcutTimer = setTimeout(() => box.classList.remove('opening'), 700);
      try {
        await api('/run/' + encodeURIComponent(openShortcut), 'POST', 5000);
        toast('已打开 ' + openShortcutName(), 'ok');
      } catch (_) {
        toast(t('panel.pcNoAnswer'), 'err');
      }
    });
"""
    s = s.replace(anchors[5], handler + anchors[5], 1)
    open(p, "w", encoding="utf-8", newline="").write(s)
    print("media card patched:", p)


def patch_listen_perf(www):
    """小米3（WebView 88）听电脑声音防卡补丁（pb-listen-jitter-v2）：
    向 Agent 请求 compact=1（24k/16bit/100ms 包），手机端合并 + typed array 解码，
    WebAudio 固定用 playback 缓冲，并增加自适应抖动缓冲（初始 0.18s，欠载最多加到 0.6s），
    避免 Wi-Fi 抖动或旧机主线程偶发卡顿造成断音。"""
    p = os.path.join(www, "widgets", "controls.js")
    s = open(p, encoding="utf-8").read()
    if "pb-listen-jitter-v2" in s:
        return
    if "const flushPcmBatch" in s:
        raise SystemExit("检测到旧版听音补丁，请从原版 installed_apk 重新生成干净的 build_apk 后再打补丁")

    old_fetch = "    const response = await fetch(API + '/controls/listen?widget=' + encodeURIComponent(key), { headers: PANEL_HEADERS, signal: own.signal });"
    new_fetch = "    const response = await fetch(API + '/controls/listen?widget=' + encodeURIComponent(key) + '&compact=1', { headers: PANEL_HEADERS, signal: own.signal });"

    anchor_reader = "    const reader = response.body.getReader(), decoder = new TextDecoder(); let text = '';\n"
    add_reader = anchor_reader + """    // 定制（pb-listen-jitter-v2）：把 PCM 小包合并成约 50–100ms 再解码播放，用 typed array 直接拷贝，
    // 避免旧 WebView 每秒创建上百个 AudioBuffer/Source 卡住主线程。
    let pcmPending = null;
    const flushPcmBatch = (out) => {
      if (!pcmPending || !pcmPending.b64) { pcmPending = null; return; }
      const p = pcmPending; pcmPending = null;
      const bin = atob(p.b64);
      const raw = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) raw[i] = bin.charCodeAt(i);
      const frames = p.frames, chn = p.channels;
      if (!Number.isInteger(frames) || !frames) return;
      const buffer = out.createBuffer(chn, frames, p.rate);
      if (p.encoding === 'IeeeFloat' && p.bits === 32) {
        const src = new Float32Array(raw.buffer, 0, frames * chn);
        for (let c = 0; c < chn; c++) {
          const dst = buffer.getChannelData(c);
          for (let f = 0, o = c; f < frames; f++, o += chn) dst[f] = src[o];
        }
      } else if (p.bits === 16) {
        const src = new Int16Array(raw.buffer, 0, frames * chn);
        for (let c = 0; c < chn; c++) {
          const dst = buffer.getChannelData(c);
          for (let f = 0, o = c; f < frames; f++, o += chn) dst[f] = src[o] / 32768;
        }
      } else {
        const view = new DataView(raw.buffer);
        for (let c = 0; c < chn; c++) {
          const dst = buffer.getChannelData(c);
          for (let f = 0, o = c; f < frames; f++, o += chn) dst[f] = view.getInt32(o * 4, true) / 2147483648;
        }
      }
      const source = out.createBufferSource(); source.buffer = buffer; source.connect(out.destination);
      // 定制（pb-listen-jitter-v2）：预留约 0.18s 抖动缓冲，吸收 Wi-Fi 抖动和旧机主线程卡顿；
      // 一旦欠载则自适应加大 0.07s（最多 0.6s），避免每隔几十毫秒断一下。
      let next = listenPlayer.next;
      const now = out.currentTime;
      if (!(next > 0)) next = now + Math.max(0.18, listenPlayer.lead || 0.18);
      else if (next < now + 0.01) {
        listenPlayer.lead = Math.min(0.6, (listenPlayer.lead || 0.18) + 0.07);
        next = now + listenPlayer.lead;
        listenPlayer.underruns = (listenPlayer.underruns || 0) + 1;
      }
      source.start(next); listenPlayer.next = next + buffer.duration;
    };

"""

    old_decode = """        const raw = Uint8Array.from(atob(packet.data), c => c.charCodeAt(0)); const view = new DataView(raw.buffer);
        const bytes = packet.bits / 8, frames = raw.length / bytes / packet.channels;
        if (!Number.isInteger(frames) || ![16, 32].includes(packet.bits)) throw new Error(tp('Unsupported audio format'));
        const buffer = out.createBuffer(packet.channels, frames, packet.rate);
        for (let channel = 0; channel < packet.channels; channel++) {
          const samples = buffer.getChannelData(channel);
          for (let frame = 0; frame < frames; frame++) {
            const offset = (frame * packet.channels + channel) * bytes;
            samples[frame] = packet.encoding === 'IeeeFloat' ? view.getFloat32(offset, true)
              : packet.bits === 16 ? view.getInt16(offset, true) / 32768 : view.getInt32(offset, true) / 2147483648;
          }
        }
        const source = out.createBufferSource(); source.buffer = buffer; source.connect(out.destination);
        let next = listenPlayer.next;
        if (next < out.currentTime) next = out.currentTime + 0.06;
        source.start(next); listenPlayer.next = next + buffer.duration;"""
    new_decode = """        const bytes = packet.bits / 8, chn = packet.channels;
        if (![16, 32].includes(packet.bits)) throw new Error(tp('Unsupported audio format'));
        let pad = 0; if (packet.data.endsWith('==')) pad = 2; else if (packet.data.endsWith('=')) pad = 1;
        const pktFrames = (packet.data.length * 3 / 4 - pad) / bytes / chn;
        if (!Number.isInteger(pktFrames) || pktFrames <= 0) throw new Error(tp('Unsupported audio format'));
        if (pcmPending && (pcmPending.rate !== packet.rate || pcmPending.channels !== chn || pcmPending.bits !== packet.bits || pcmPending.encoding !== packet.encoding)) flushPcmBatch(out);
        if (!pcmPending) pcmPending = { b64: '', frames: 0, rate: packet.rate, channels: chn, bits: packet.bits, encoding: packet.encoding };
        pcmPending.b64 += packet.data; pcmPending.frames += pktFrames;
        if (pcmPending.frames >= Math.round(packet.rate * 0.05)) flushPcmBatch(out);"""

    old_tail = """        if (pcmPending.frames >= Math.round(packet.rate * 0.05)) flushPcmBatch(out);
      }
    }
  } catch (e) { if (!own.signal.aborted && !listenPlayer.again) fail(e); }"""
    new_tail = """        if (pcmPending.frames >= Math.round(packet.rate * 0.05)) flushPcmBatch(out);
      }
    }
    if (listenPlayer.ctl === own && listenPlayer.context && pcmPending) flushPcmBatch(listenPlayer.context);
  } catch (e) { if (!own.signal.aborted && !listenPlayer.again) fail(e); }"""

    old_high_water = "        if (listenPlayer.next > out.currentTime + 0.5) continue;"
    new_high_water = "        // 定制（pb-listen-jitter-v2）：积压超过 1.2 秒才丢包，避免 Wi-Fi 短暂突发后误丢刚到的音频。\n        if (listenPlayer.next > out.currentTime + 1.2) continue;"

    old_ctx = "const newListenOutput = () => new (window.AudioContext || window.webkitAudioContext)(callLink ? { latencyHint: 'playback' } : undefined);"
    new_ctx = """// 定制（pb-listen-jitter-v2）：固定用 playback 模式，让旧机音频输出缓冲更大、减少爆音/断音；
// 不支持 latencyHint 的老 WebView 回退到默认构造。
const newListenOutput = () => {
  const A = window.AudioContext || window.webkitAudioContext;
  try { return new A({ latencyHint: 'playback' }); } catch (_) { return new A(); }
};"""

    if old_fetch not in s:
        raise SystemExit("controls.js 中找不到 listen fetch 代码，可能上游已改版")
    s = s.replace(old_fetch, new_fetch, 1)
    if s.count(anchor_reader) != 1:
        raise SystemExit("controls.js 中找不到 reader 代码位置")
    s = s.replace(anchor_reader, add_reader, 1)
    if old_decode not in s:
        raise SystemExit("controls.js 中找不到原版解码播放代码，可能上游已改版")
    s = s.replace(old_decode, new_decode, 1)
    if old_tail not in s:
        raise SystemExit("controls.js 中找不到 listening 循环结尾代码")
    s = s.replace(old_tail, new_tail, 1)
    if old_high_water not in s:
        raise SystemExit("controls.js 中找不到高水位丢包判断")
    s = s.replace(old_high_water, new_high_water, 1)
    if old_ctx not in s:
        raise SystemExit("controls.js 中找不到 AudioContext 构造代码")
    s = s.replace(old_ctx, new_ctx, 1)
    old_start = "  listenPlayer.ctl = own; listenPlayer.context = mine; listenPlayer.ready = false; listenPlayer.silence = false;"
    new_start = old_start + "\n  listenPlayer.lead = 0.18; listenPlayer.underruns = 0; listenPlayer.next = 0;"
    if old_start not in s:
        raise SystemExit("controls.js 中找不到听音启动初始化代码")
    s = s.replace(old_start, new_start, 1)
    open(p, "w", encoding="utf-8", newline="").write(s)
    print("listen perf patched (v2 jitter):", p)

def main():
    if len(sys.argv) < 2:
        raise SystemExit("用法: python patch_assets.py <www目录> [pb-fixes.css 路径]")
    www = os.path.abspath(sys.argv[1])
    here = os.path.dirname(os.path.abspath(__file__))
    css = os.path.abspath(sys.argv[2]) if len(sys.argv) >= 3 else os.path.join(here, "pb-fixes.css")
    if not os.path.isdir(www):
        raise SystemExit("找不到 www 目录: " + www)

    # 1) index.html 引入补丁样式和旧版 WebView 容器查询兼容层
    p = os.path.join(www, "index.html")
    s = open(p, encoding="utf-8").read()
    if "pb-fixes.css" not in s:
        old_link = '<link rel="stylesheet" href="safe-gfx.css">'
        if old_link not in s:
            raise SystemExit("index.html 中找不到 safe-gfx.css 链接")
        s = s.replace(old_link, old_link + '\n<link rel="stylesheet" href="pb-fixes.css">', 1)
    if "pb-cq.js" not in s:
        old_script = '<script defer src="cq-units.js"></script>'
        if old_script not in s:
            raise SystemExit("index.html 中找不到 cq-units.js 脚本")
        s = s.replace(old_script, old_script + '\n<script src="pb-cq.js"></script>', 1)
    open(p, "w", encoding="utf-8", newline="").write(s)

    # 2) 美化右上角 1x3 关机组件（红色电源图标 + 中文标签 + 长按2秒提示）
    p = os.path.join(www, "widgets", "controls.js")
    s = open(p, encoding="utf-8").read()
    old = """      else if (mode === 'power') {
        const group = h('div', 'deck-power-grid'); box.append(group);
        // each button can be hidden in the widget's options (#1308); saved widgets default sleep/restart/shutdown to shown and hibernate to hidden
        const shown = ['sleep', 'restart', 'shutdown', 'hibernate'].filter(action =>
          action === 'hibernate' ? o.showHibernate === true : o['show' + action[0].toUpperCase() + action.slice(1)] !== false);
        const components = shown.map(action => { const item = h('div', 'deck-power-item'); group.append(item); return hold(item, o, action); });
        component = { render(data) { components.forEach(c => c.render(data)); }, destroy() { components.forEach(c => c.destroy()); } };
      } else if (mode === 'duck') {"""
    new = """      else if (mode === 'power') {
        const group = h('div', 'deck-power-grid'); box.append(group);
        // each button can be hidden in the widget's options (#1308); saved widgets default sleep/restart/shutdown to shown and hibernate to hidden
        const shown = ['sleep', 'restart', 'shutdown', 'hibernate'].filter(action =>
          action === 'hibernate' ? o.showHibernate === true : o['show' + action[0].toUpperCase() + action.slice(1)] !== false);
        const pwNames = { sleep: '睡眠', restart: '重启', shutdown: '关机', hibernate: '休眠' };
        const powerIcon = '<span class="pb-pw-icon" aria-hidden="true"><svg viewBox="0 0 24 24" focusable="false"><path class="pb-pw-arc" d="M7.1 5.6a8.2 8.2 0 1 0 9.8 0"/><path class="pb-pw-bar" d="M12 2.8v8.4"/></svg></span>';
        const components = shown.map(action => {
          const item = h('div', 'deck-power-item pb-pw-item pw-' + action); group.append(item);
          const comp = hold(item, o, action);
          const btn = item.querySelector('.deck-hold'), cap = item.querySelector('.deck-caption');
          const name = pwNames[action] || action;
          if (btn) {
            btn.classList.add('pb-pw-btn');
            btn.innerHTML = powerIcon + '<span class="pb-pw-label">' + name + '</span>';
            btn.setAttribute('aria-label', name + '（长按2秒）');
          }
          if (cap) { cap.classList.add('pb-pw-hint'); cap.textContent = '长按2秒'; }
          return comp;
        });
        box.classList.add('pb-pw-box');
        component = { render(data) { components.forEach(c => c.render(data)); }, destroy() { components.forEach(c => c.destroy()); } };
      } else if (mode === 'duck') {"""
    if "pb-pw-btn" not in s:
        if old not in s:
            raise SystemExit("controls.js 中找不到原版 power 代码块，可能上游已改版")
        s = s.replace(old, new, 1)
        open(p, "w", encoding="utf-8", newline="").write(s)

    # 2b) 音乐卡片：点击打开预设快捷键 + 音量条滑动不翻页
    patch_media_card(www)

    # 2c) 小米3 听电脑声音性能补丁（compact 流 + 50ms 合并 + typed array 解码）
    patch_listen_perf(www)

    # 3) 复制修复样式
    if not os.path.exists(css):
        raise SystemExit("找不到 pb-fixes.css: " + css)
    shutil.copyfile(css, os.path.join(www, "pb-fixes.css"))
    print("assets patched:", www)


if __name__ == "__main__":
    main()
