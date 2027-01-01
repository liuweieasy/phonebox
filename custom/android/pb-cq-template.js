/* PhoneBox container-query polyfill for WebView < 105 (Chromium 88 on MI 3) */
(function () {
  'use strict';
  if (window.CSS && CSS.supports && CSS.supports('container-type', 'size')) return;
  var root = document.documentElement;
  root.classList.add('pb-no-cq');
  var COND_SRC = __COND_SRC__;
  var CONTAINERS = ['.w', '.q-card', '.q-dial', '.key.k-isz-m', '.key.k-isz-l', '.key.k-isz-max', '.wc', '.pgb', '.pgb-b', '.gd-rows', '.w.ha-voice', '.radio-carousel', '.deck-mic-big', 'html[data-theme="tiles"] .key:not(.k-isz-max):not(.k-cover)'];
  var SEL = CONTAINERS.join(',');
  var tests = [];
  for (var key in COND_SRC) {
    if (!Object.prototype.hasOwnProperty.call(COND_SRC, key)) continue;
    try { tests.push([key, new Function('w', 'h', 'fs', 'return (' + COND_SRC[key] + ');')]); } catch (e) {}
  }
  function px(v) { var n = parseFloat(v); return isFinite(n) ? n : 0; }
  function measure(el) {
    var cs = getComputedStyle(el), r = el.getBoundingClientRect();
    var w = r.width - px(cs.paddingLeft) - px(cs.paddingRight) - px(cs.borderLeftWidth) - px(cs.borderRightWidth);
    var h = r.height - px(cs.paddingTop) - px(cs.paddingBottom) - px(cs.borderTopWidth) - px(cs.borderBottomWidth);
    var fs = parseFloat(cs.fontSize) || 16;
    return [w > 0 ? w : 0, h > 0 ? h : 0, fs];
  }
  function update(el) {
    if (!el || el.nodeType !== 1 || !el.matches) return;
    var m = measure(el), ids = [];
    for (var i = 0; i < tests.length; i++) {
      var t = tests[i], ok = false;
      try { ok = t[1](m[0], m[1], m[2]); } catch (e) {}
      if (ok) ids.push(t[0]);
    }
    var v = ids.join(' ');
    if (el.getAttribute('data-pb-cqx') !== v) el.setAttribute('data-pb-cqx', v);
  }
  var tracked = [], seen = typeof WeakSet !== 'undefined' ? new WeakSet() : null;
  var ro = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(function (entries) {
    for (var i = 0; i < entries.length; i++) update(entries[i].target);
  }) : null;
  function register(el) {
    if (!el || el.nodeType !== 1 || !el.matches || !el.matches(SEL)) return;
    if (seen && seen.has(el)) { update(el); return; }
    if (seen) seen.add(el);
    tracked.push(el);
    if (ro) ro.observe(el);
    update(el);
  }
  function scan(node) {
    if (!node) return;
    if (node.nodeType === 1) register(node);
    if (node.querySelectorAll) {
      var list = node.querySelectorAll(SEL);
      for (var i = 0; i < list.length; i++) register(list[i]);
    }
  }
  function refresh() { for (var i = 0; i < tracked.length; i++) update(tracked[i]); }
  function start() {
    scan(document.documentElement);
    if (window.MutationObserver) {
      new MutationObserver(function (muts) {
        for (var i = 0; i < muts.length; i++) {
          var m = muts[i];
          if (m.type === 'childList') {
            for (var j = 0; j < m.addedNodes.length; j++) scan(m.addedNodes[j]);
          } else if (m.type === 'attributes') {
            register(m.target);
            if (m.target.querySelectorAll) scan(m.target);
          }
        }
      }).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['class', 'style'] });
    }
    window.addEventListener('resize', function () { refresh(); setTimeout(refresh, 100); }, { passive: true });
    window.addEventListener('orientationchange', function () { setTimeout(refresh, 150); });
    [50, 250, 800, 1800, 3500].forEach(function (ms) { setTimeout(refresh, ms); });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
  else start();
})();

