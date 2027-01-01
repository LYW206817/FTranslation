/* 划词与输入框预览共用客户端的结果卡尺寸。样式只挂在扩展自己的 shadow root。 */
if(!globalThis.FTResultCardStyle){
  globalThis.FTResultCardStyle=new CSSStyleSheet();
  FTResultCardStyle.replaceSync(`
    .rd {
      color-scheme:light dark;
      --bg:light-dark(#fff,#1e242e);--ink:light-dark(#192338,#edf3ff);
      --secondary:light-dark(#53647b,#afbdd2);--panel:light-dark(#f3f6fa,#293343);
      --rule:light-dark(#d9e3ef,#3c4859);--accent:light-dark(#2858ed,#87acff);
      --soft:light-dark(#edf3ff,#2b3c56);--link:light-dark(#1e50d1,#adcaff);
      --on:light-dark(#fff,#101e36);--shadow:light-dark(#15365b1f,#0007);
      --ft-mark-blue:light-dark(#2961ee,#87acff);--ft-mark-mint:light-dark(#00a78f,#5edbca);
      --control:34px;color:var(--ink);direction:ltr;
      font:14px/1.5 "Segoe UI","Microsoft YaHei UI",system-ui,sans-serif;
      text-align:left;letter-spacing:normal;word-spacing:normal;white-space:normal;
      user-select:none;max-width:calc(100vw - 16px);
    }
    .rd[data-theme=light] {color-scheme:light}
    .rd[data-theme=dark] {color-scheme:dark}
    * {box-sizing:border-box}
    [hidden] {display:none!important}
    button {
      appearance:none;border:0;padding:5px 9px;margin:0;background:transparent;color:var(--secondary);
      font:inherit;font-weight:500;border-radius:9px;line-height:1.35;min-height:var(--control);
      display:inline-flex;align-items:center;justify-content:center;gap:6px;white-space:nowrap;
      touch-action:manipulation;cursor:pointer;transition:background-color .12s,color .12s;
    }
    button:disabled {opacity:.45;cursor:default}
    button:enabled:is(:hover,[aria-pressed=true],[aria-expanded=true]) {background:var(--soft);color:var(--link)}
    :focus-visible {outline:2px solid var(--accent);outline-offset:1px}
    .ri {width:16px;height:16px;flex:none;stroke:currentColor;fill:none;stroke-width:1.65;stroke-linecap:round;stroke-linejoin:round}
    .rd-translate,.rd-toast {
      font-size:14px;background:var(--bg);border:1px solid var(--rule);padding:5px 10px;
      border-radius:10px;box-shadow:0 3px 12px var(--shadow);display:flex;align-items:center;gap:6px;
    }
    .rd-translate {color:var(--link)}
    .rd-translate .ft-logo {width:20px;height:20px}
    .rd-toast {padding-inline:12px 3px;max-width:340px}
    .rd-card {
      position:relative;background:var(--bg);display:flex;flex-direction:column;width:420px;
      max-width:100%;max-height:calc(100dvh - 16px);min-width:0;padding:10px 18px 14px;
      border:1px solid var(--rule);border-radius:15px;box-shadow:0 9px 25px var(--shadow),0 1px 4px var(--shadow);
    }
    .rd-card.long {width:544px;padding-inline:22px}
    .rd-card.long.enlarged {width:692px;padding-inline:26px}
    .rd-head {display:flex;align-items:center;flex:none;min-height:36px;margin-right:-8px}
    .rd-head .ft-logo {width:26px;height:26px;margin-right:7px;flex:none}
    .rd-dir {display:flex;align-items:center;gap:1px;font-size:13.5px;white-space:nowrap;color:var(--secondary);min-width:0}
    .rd-dir span {min-width:1em;overflow:hidden;text-overflow:ellipsis}
    .rd-tgt {padding:4px 2px 4px 3px;color:var(--ink);gap:5px;min-width:0}
    .rd-tgt .ri {width:13px;height:13px;color:var(--secondary)}
    .rd-voice {padding:3px;min-width:27px;flex:none}
    .rd-voice .ri {width:15px;height:15px}
    .rd-ribbon {flex:1 1 0;display:block;min-width:0;margin:0 5px;pointer-events:none}
    .rd-ribbon svg {display:block;margin:auto;width:100%;height:36px;max-width:166px;mask-image:linear-gradient(90deg,transparent,#000 24%,#000 76%,transparent)}
    .rd-symbol {min-width:32px;padding:0;flex:none}
    .rd-symbol[aria-pressed=true] .ri path {fill:currentColor}
    .rd-content {
      margin-top:9px;min-height:0;overflow-wrap:anywhere;font-size:17px;line-height:27px;
      overflow:auto;overscroll-behavior:contain;max-height:min(55dvh,440px);
      scrollbar-width:thin;scrollbar-color:var(--rule) transparent;
    }
    .rd-content:focus-visible {outline-offset:-2px;border-radius:5px}
    .rd-content p,.rd-content output,.rd-probe {display:block;white-space:pre-wrap;overflow-wrap:anywhere;margin:0}
    .rd-probe {position:absolute;visibility:hidden;width:382px;line-height:27px;font-size:17px;pointer-events:none}
    .rd-target:lang(en),.rd-probe:lang(en) {font-size:18px}
    .rd-source {font-size:15px;line-height:1.65;color:var(--secondary)}
    .rd-target+.rd-source {margin-top:12px}
    .rd-content p+p {margin-top:12px}
    .long .rd-content,.long .rd-target {font-size:16px;line-height:26px}
    .long.enlarged .rd-content {max-height:min(65dvh,620px)}
    .enlarged .rd-content,.enlarged .rd-target {font-size:17px;line-height:29px}
    .long .rd-source:first-child {margin-top:0}
    .rd-pair+.rd-pair {margin-top:16px}
    .rd-pair .rd-source {margin-top:0;margin-bottom:2px}
    .rd-foot {display:flex;align-items:center;flex:none;gap:5px;justify-content:space-between;margin-top:16px;flex-wrap:wrap}
    .long .rd-foot {padding-top:11px;border-top:1px solid var(--rule);margin-top:12px}
    .rd-foot button {font-size:13.5px}
    .rd-fold {margin-left:-4px;padding:3px 6px}
    .rd-fold .ri {width:12px;height:12px}
    .rd-fold[aria-expanded=true] .ri {transform:rotate(180deg)}
    .rd-actions {margin-left:auto;display:flex;align-items:center;gap:6px}
    .rd-views {display:flex;border:1px solid var(--rule);padding:2px;gap:1px;border-radius:9px;background:var(--panel)}
    .rd-views button {min-height:28px;border-radius:7px;padding:4px 10px}
    .rd-views button[aria-pressed=true] {background:var(--bg);color:var(--link);box-shadow:0 1px 4px var(--shadow)}
    .rd-actions .rd-main {min-width:78px;background:var(--accent);color:var(--on);border-radius:10px;font-weight:600}
    .rd-actions .rd-main:enabled:hover {background:color-mix(in srgb,var(--accent) 88%,var(--ink));color:var(--on)}
    .rd-pop {
      z-index:2;width:min(200px,100%);position:absolute;padding:5px;background:var(--bg);
      border:1px solid var(--rule);border-radius:12px;box-shadow:0 5px 20px var(--shadow);
      max-height:min(244px,calc(100dvh - 72px));overflow:auto;overscroll-behavior:contain;
      scrollbar-width:thin;scrollbar-color:var(--rule) transparent;
    }
    .rd-pop button {width:100%;min-height:36px;padding:4px 10px;justify-content:space-between;color:var(--ink);font-size:14px;white-space:normal;text-align:left}
    .rd-pop button[aria-selected=true] {color:var(--link);background:var(--soft);font-weight:600}
    .rd-pop button.current {box-shadow:inset 0 0 0 1.5px var(--accent)}
    .rd-note {font-size:13px;line-height:1.55;color:var(--secondary);margin-top:6px;overflow-wrap:anywhere}
    .rd-note:empty {display:none}
    .rd-state {font-size:14px;color:var(--secondary)}
    [data-speaking=target] .rd-target,[data-speaking=source] .rd-source {color:var(--link)}
    @media(max-width:430px) {
      .rd .rd-card,.rd .rd-card.long,.rd .rd-card.long.enlarged {padding:9px 12px 12px}
      .rd-head .ft-logo {width:23px;height:23px;margin-right:4px}
      .rd-head .rd-symbol {min-width:28px}
      .rd-ribbon {margin:0 2px}
      .rd-actions .rd-main {min-width:68px}
      .rd-views button {padding-inline:7px}
      .rd-content {font-size:16px}
    }
    @media(max-width:348px),(pointer:coarse) and (max-width:480px) {
      .rd-head {flex-wrap:wrap;margin-right:0}
      .rd-dir {order:5;flex-basis:100%;min-height:32px}
      .rd-ribbon {height:28px}
      .rd-head .rd-symbol {min-width:32px}
      .rd-views button {padding-inline:6px}
    }
    @media(pointer:coarse) {
      .rd {--control:44px}
      .rd .rd-head .rd-voice,.rd .rd-head .rd-symbol,.rd .rd-views button,.rd .rd-pop button {min-height:44px;min-width:44px}
      .rd-foot button {min-height:44px}
    }
    @media(prefers-reduced-motion:reduce) {button {transition:none}}
    @media(forced-colors:active) {
      .rd-card,.rd-pop,.rd-translate,.rd-main {border:1px solid ButtonText}
      .rd-pop button.current,:focus-visible {outline:2px solid Highlight;outline-offset:-2px}
    }
  `);
}
