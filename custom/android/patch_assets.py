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

    # 3) 复制修复样式
    if not os.path.exists(css):
        raise SystemExit("找不到 pb-fixes.css: " + css)
    shutil.copyfile(css, os.path.join(www, "pb-fixes.css"))
    print("assets patched:", www)


if __name__ == "__main__":
    main()
