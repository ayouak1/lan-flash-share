namespace LanFlashShare
{
    internal static class WebUiHtml
    {
        public static string GetHtml()
        {
            return @"<!DOCTYPE html>
<html lang=""zh-CN"">
<head>
<meta charset=""UTF-8"" />
<meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" />
<title>局域网极速快传</title>
<style>
  :root {
    --bg: #070B14;
    --text: #F8FAFC;
    --muted: #94A3B8;
    --dim: #64748B;
    --border: rgba(255,255,255,0.08);
    --highlight: rgba(255,255,255,0.08);
    --blue: #2563EB;
    --cyan: #06B6D4;
    --emerald: #10B981;
  }
  * { box-sizing: border-box; user-select: none; }
  html, body {
    margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden;
    background:
      radial-gradient(900px circle at 18% 12%, rgba(37,99,235,0.22), transparent 55%),
      radial-gradient(700px circle at 85% 88%, rgba(6,182,212,0.14), transparent 50%),
      var(--bg);
    color: var(--text);
    font-family: 'Microsoft YaHei UI', 'Segoe UI', system-ui, -apple-system, sans-serif;
    font-size: 13px;
    -webkit-font-smoothing: antialiased;
  }
  ::-webkit-scrollbar { width: 6px; height: 6px; }
  ::-webkit-scrollbar-track { background: transparent; }
  ::-webkit-scrollbar-thumb { background: rgba(255,255,255,0.14); border-radius: 99px; }
  ::-webkit-scrollbar-thumb:hover { background: rgba(255,255,255,0.25); }

  .app {
    display: flex; flex-direction: column; height: 100vh; padding: 14px 16px; gap: 12px;
  }
  .glass-panel {
    background: linear-gradient(180deg, rgba(255,255,255,0.045) 0%, rgba(255,255,255,0.02) 100%);
    border: 1px solid var(--border);
    box-shadow: inset 0 1px 0 var(--highlight), 0 12px 32px rgba(0,0,0,0.28);
    border-radius: 18px;
  }
  .glass-card {
    background: rgba(13, 19, 33, 0.72);
    border: 1px solid var(--border);
    box-shadow: inset 0 1px 0 rgba(255,255,255,0.06);
    border-radius: 14px;
  }
  .mono { font-family: 'Cascadia Mono', 'Consolas', monospace; font-variant-numeric: tabular-nums; }
  button {
    font-family: inherit; cursor: pointer; border: none; outline: none; transition: all .15s ease;
    color: inherit; background: transparent;
  }
  button:disabled { opacity: 0.45; cursor: not-allowed; }
  input { font-family: inherit; outline: none; border: none; color: var(--text); background: transparent; user-select: text; }

  /* Header */
  .header {
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    padding-bottom: 10px; border-bottom: 1px solid rgba(255,255,255,0.06); flex-shrink: 0;
  }
  .brand { display: flex; align-items: center; gap: 11px; }
  .brand-icon {
    width: 36px; height: 36px; border-radius: 11px;
    background: linear-gradient(135deg, #2563EB, #06B6D4);
    box-shadow: 0 0 22px rgba(37,99,235,0.45), inset 0 1px 1px rgba(255,255,255,0.4);
    display: flex; align-items: center; justify-content: center; color: #fff;
  }
  .brand-title { font-size: 14.5px; font-weight: 700; display: flex; align-items: center; gap: 8px; }
  .anon-pill {
    display: inline-flex; align-items: center; gap: 6px; padding: 2px 8px; border-radius: 99px;
    background: rgba(16,185,129,0.12); border: 1px solid rgba(16,185,129,0.25); color: #34D399;
    font-size: 11px; font-weight: 600;
  }
  .dot { width: 6px; height: 6px; border-radius: 50%; background: #34D399; display: inline-block; }
  .brand-sub { font-size: 11px; color: var(--muted); margin-top: 2px; }
  .header-actions { display: flex; align-items: center; gap: 8px; }
  .hdr-pill {
    display: inline-flex; align-items: center; gap: 6px; padding: 6px 11px; border-radius: 11px;
    font-size: 12px; color: #CBD5E1;
  }
  .hdr-pill:hover { background: rgba(255,255,255,0.09); color: #fff; }

  /* Main 2-column grid */
  .main {
    flex: 1; min-height: 0; display: grid; grid-template-columns: 1fr 1.05fr; gap: 14px;
  }
  .col { display: flex; flex-direction: column; gap: 12px; min-height: 0; }

  /* Broadcast Core */
  .drop-core {
    position: relative; overflow: hidden; padding: 20px 18px;
    display: flex; flex-direction: column; align-items: center; justify-content: center; text-align: center;
    min-height: 225px; transition: border-color .2s, background .2s;
  }
  .drop-core.dragover {
    border-color: rgba(34,211,238,0.8) !important;
    background: linear-gradient(180deg, rgba(6,182,212,0.16) 0%, rgba(37,99,235,0.08) 100%) !important;
  }
  @keyframes haloSpin { from { transform: rotate(0deg); } to { transform: rotate(360deg); } }
  @keyframes rippleOut { 0% { transform: scale(0.75); opacity: 0.42; } 100% { transform: scale(1.72); opacity: 0; } }
  .ring-ripple {
    position: absolute; width: 145px; height: 145px; border-radius: 50%;
    border: 1px solid rgba(34,211,238,0.22); pointer-events: none;
    animation: rippleOut 3.4s cubic-bezier(0.16, 1, 0.3, 1) infinite;
  }
  .ring-ripple.b { border-color: rgba(59,130,246,0.2); animation-delay: 1.7s; }
  .ring-halo {
    position: absolute; width: 210px; height: 210px; border-radius: 50%;
    border: 1px dashed rgba(255,255,255,0.1); pointer-events: none;
    animation: haloSpin 16s linear infinite;
  }
  .core-badge {
    width: 56px; height: 56px; border-radius: 16px; z-index: 2; margin-bottom: 12px;
    background: linear-gradient(145deg, rgba(37,99,235,0.3), rgba(6,182,212,0.18));
    border: 1px solid rgba(56,189,248,0.36);
    box-shadow: 0 0 32px rgba(37,99,235,0.28), inset 0 1px 1px rgba(255,255,255,0.24);
    display: flex; align-items: center; justify-content: center; color: #67E8F9;
  }
  .core-title { font-size: 13.5px; font-weight: 600; z-index: 2; }
  .kbd {
    padding: 1px 6px; border-radius: 5px; background: rgba(255,255,255,0.1);
    color: #67E8F9; font-size: 11px;
  }
  .core-sub { font-size: 11.5px; color: var(--muted); margin-top: 4px; z-index: 2; }
  .core-btns { display: flex; flex-wrap: wrap; justify-content: center; gap: 8px; margin-top: 14px; z-index: 2; }
  .btn-primary {
    background: linear-gradient(135deg, #2563EB, #0EA5E9);
    box-shadow: 0 4px 16px rgba(37,99,235,0.35), inset 0 1px 0 rgba(255,255,255,0.25);
    color: #fff; font-weight: 600; font-size: 12px; padding: 7px 14px; border-radius: 11px;
    display: inline-flex; align-items: center; gap: 6px;
  }
  .btn-primary:hover { filter: brightness(1.1); transform: translateY(-1px); }
  .btn-glass {
    background: rgba(13, 19, 33, 0.72); border: 1px solid var(--border);
    color: #E2E8F0; font-size: 12px; padding: 7px 13px; border-radius: 11px;
    display: inline-flex; align-items: center; gap: 6px;
  }
  .btn-glass:hover { background: rgba(255,255,255,0.1); color: #fff; }
  .btn-ghost { color: var(--muted); font-size: 12px; padding: 7px 10px; border-radius: 10px; }
  .btn-ghost:hover { color: #fff; background: rgba(255,255,255,0.06); }

  /* Outgoing list */
  .queue-panel { flex: 1; min-height: 0; padding: 13px 14px; display: flex; flex-direction: column; gap: 10px; }
  .panel-head { display: flex; align-items: center; justify-content: space-between; font-size: 12px; flex-shrink: 0; }
  .scroll-list { flex: 1; min-height: 0; overflow-y: auto; display: flex; flex-direction: column; gap: 8px; padding-right: 2px; }
  .file-row {
    padding: 9px 11px; display: flex; align-items: center; justify-content: space-between; gap: 10px; flex-shrink: 0;
  }
  .file-left { display: flex; align-items: center; gap: 9px; min-width: 0; flex: 1; }
  .ext-badge {
    padding: 3px 7px; border-radius: 7px; font-size: 10.5px; font-weight: 700; flex-shrink: 0;
    border: 1px solid transparent;
  }
  .ext-img { background: rgba(59,130,246,0.16); color: #60A5FA; border-color: rgba(59,130,246,0.28); }
  .ext-zip { background: rgba(245,158,11,0.16); color: #FBBF24; border-color: rgba(245,158,11,0.28); }
  .ext-apk { background: rgba(16,185,129,0.16); color: #34D399; border-color: rgba(16,185,129,0.28); }
  .ext-def { background: rgba(148,163,184,0.14); color: #CBD5E1; border-color: rgba(148,163,184,0.25); }
  .file-name { font-size: 12.5px; font-weight: 500; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .file-meta { font-size: 11px; color: var(--muted); flex-shrink: 0; display: flex; align-items: center; gap: 10px; }
  .icon-btn-x { color: var(--dim); font-size: 13px; padding: 2px 5px; border-radius: 6px; }
  .icon-btn-x:hover { color: #FB7185; background: rgba(251,113,133,0.12); }

  /* Right Stream Panel */
  .stream-panel { padding: 14px; display: flex; flex-direction: column; gap: 10px; min-height: 0; }
  .stream-head {
    display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px;
    padding-bottom: 10px; border-bottom: 1px solid rgba(255,255,255,0.06); flex-shrink: 0;
  }
  .seg-tabs {
    background: rgba(0,0,0,0.34); border: 1px solid rgba(255,255,255,0.06);
    padding: 3px; border-radius: 11px; display: flex; gap: 2px;
  }
  .seg-tab {
    padding: 4px 10px; border-radius: 8px; font-size: 11.5px; font-weight: 500; color: var(--muted);
  }
  .seg-tab.active { background: rgba(255,255,255,0.14); color: #fff; }
  .stream-tools { display: flex; align-items: center; gap: 6px; }
  .nick-box {
    display: inline-flex; align-items: center; gap: 4px; padding: 4px 9px; border-radius: 9px;
    background: rgba(13,19,33,0.72); border: 1px solid var(--border); font-size: 11.5px; color: var(--muted);
  }
  .nick-input { width: 78px; font-size: 11.5px; color: #E2E8F0; font-weight: 500; }
  .btn-dl-all {
    background: rgba(16,185,129,0.16); color: #34D399; border: 1px solid rgba(16,185,129,0.28);
    padding: 4px 10px; border-radius: 9px; font-size: 11.5px; font-weight: 600;
  }
  .btn-dl-all:hover:not(:disabled) { background: rgba(16,185,129,0.28); }

  /* Stream Cards */
  .img-card { padding: 11px; display: flex; flex-direction: column; gap: 9px; flex-shrink: 0; }
  .img-card-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
  .img-actions { display: flex; align-items: center; gap: 4px; flex-shrink: 0; }
  .act-pill {
    padding: 4px 8px; border-radius: 8px; font-size: 11px; color: #CBD5E1;
    background: rgba(255,255,255,0.06); display: inline-flex; align-items: center; gap: 4px;
  }
  .act-pill:hover { background: rgba(255,255,255,0.14); color: #fff; }
  .act-pill.copy:hover { background: rgba(59,130,246,0.32); color: #BFDBFE; }
  .act-pill.save:hover { background: rgba(16,185,129,0.32); color: #A7F3D0; }
  .thumb-wrap {
    height: 138px; border-radius: 10px; overflow: hidden; border: 1px solid rgba(255,255,255,0.09);
    background: #0B1221; cursor: zoom-in; display: flex; align-items: center; justify-content: center;
  }
  .thumb-wrap img { width: 100%; height: 100%; object-fit: cover; display: block; transition: transform .25s ease; }
  .thumb-wrap:hover img { transform: scale(1.02); }

  .chat-row { display: flex; flex-direction: column; gap: 3px; flex-shrink: 0; }
  .chat-row.self { align-items: flex-end; }
  .chat-bubble {
    max-width: 86%; padding: 8px 12px; border-radius: 14px; font-size: 12.5px; line-height: 1.45;
    user-select: text; position: relative; word-break: break-word;
  }
  .chat-bubble.other {
    background: rgba(13,19,33,0.78); border: 1px solid var(--border); border-top-left-radius: 4px;
  }
  .chat-bubble.self {
    background: linear-gradient(135deg, rgba(37,99,235,0.44), rgba(14,165,233,0.34));
    border: 1px solid rgba(56,189,248,0.36); border-top-right-radius: 4px;
  }
  .chat-meta {
    display: flex; align-items: center; justify-content: space-between; gap: 10px;
    font-size: 11px; color: var(--muted); margin-bottom: 3px;
  }
  .chat-sender { color: #67E8F9; font-weight: 600; }
  .chat-copy {
    font-size: 10.5px; color: var(--dim); padding: 1px 6px; border-radius: 5px;
    background: rgba(255,255,255,0.05); cursor: pointer;
  }
  .chat-copy:hover { color: #fff; background: rgba(255,255,255,0.14); }

  .empty-state {
    flex: 1; display: flex; flex-direction: column; align-items: center; justify-content: center;
    text-align: center; color: var(--dim); gap: 8px; padding: 24px;
  }

  /* Chat input */
  .input-bar {
    padding: 7px 10px; display: flex; align-items: center; gap: 8px; flex-shrink: 0;
  }
  .chat-input { flex: 1; min-width: 0; font-size: 12.5px; color: #F8FAFC; }
  .chat-input::placeholder { color: var(--dim); }

  /* Telemetry Dock */
  .dock {
    padding: 9px 14px; display: flex; align-items: center; justify-content: space-between; gap: 14px;
    flex-shrink: 0; font-size: 12px;
  }
  .dock-left { display: flex; align-items: center; gap: 9px; min-width: 0; flex: 1; }
  .dock-text { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; color: #E2E8F0; }
  .dock-right { display: flex; align-items: center; gap: 12px; flex-shrink: 0; }
  .prog-track { width: 150px; height: 6px; border-radius: 99px; background: rgba(255,255,255,0.08); overflow: hidden; }
  .prog-fill { height: 100%; width: 0%; border-radius: 99px; background: linear-gradient(90deg, #2563EB, #22D3EE); transition: width .15s linear; }

  /* Lightbox */
  .lightbox {
    position: fixed; inset: 0; background: rgba(3, 6, 14, 0.88); backdrop-filter: blur(12px);
    display: none; flex-direction: column; z-index: 99; padding: 18px;
  }
  .lightbox.open { display: flex; }
  .lb-bar { display: flex; align-items: center; justify-content: space-between; padding-bottom: 12px; }
  .lb-body { flex: 1; min-height: 0; display: flex; align-items: center; justify-content: center; }
  .lb-body img { max-width: 100%; max-height: 100%; border-radius: 12px; box-shadow: 0 20px 60px rgba(0,0,0,0.6); }

  /* Toast */
  .toast {
    position: fixed; bottom: 64px; left: 50%; transform: translateX(-50%) translateY(10px);
    background: rgba(15,23,42,0.95); border: 1px solid rgba(56,189,248,0.35); color: #F8FAFC;
    padding: 7px 14px; border-radius: 99px; font-size: 12px; opacity: 0; pointer-events: none;
    transition: all .2s ease; z-index: 120; box-shadow: 0 8px 24px rgba(0,0,0,0.45);
  }
  .toast.show { opacity: 1; transform: translateX(-50%) translateY(0); }
</style>
</head>
<body>
<div class=""app"">
  <!-- Header -->
  <div class=""header"">
    <div class=""brand"">
      <div class=""brand-icon"">
        <svg width=""19"" height=""19"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M13 2L3 14h9l-1 8 10-12h-9l1-8z""/></svg>
      </div>
      <div>
        <div class=""brand-title"">
          局域网极速快传
          <span class=""anon-pill""><span class=""dot""></span>完全匿名</span>
        </div>
        <div class=""brand-sub mono"" id=""subMeta"">UDP DISCOVERY · 6x TCP · PORT 45679</div>
      </div>
    </div>
    <div class=""header-actions"">
      <div class=""glass-card hdr-pill"">
        <svg width=""14"" height=""14"" viewBox=""0 0 24 24"" fill=""none"" stroke=""#22D3EE"" stroke-width=""2""><circle cx=""12"" cy=""12"" r=""2""/><path d=""M16.24 7.76a6 6 0 0 1 0 8.49m-8.48-.01a6 6 0 0 1 0-8.49m11.31-2.82a10 10 0 0 1 0 14.14m-14.14 0a10 10 0 0 1 0-14.14""/></svg>
        <span>在线节点 <strong id=""peerCount"" class=""mono"">0</strong></span>
      </div>
      <button class=""glass-card hdr-pill"" onclick=""sendCmd('pickDownloadDir')"" title=""更改保存目录"">
        <svg width=""14"" height=""14"" viewBox=""0 0 24 24"" fill=""none"" stroke=""#94A3B8"" stroke-width=""2""><path d=""M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z""/></svg>
        <span id=""dirLabel"">Downloads</span>
      </button>
      <button class=""glass-card hdr-pill"" onclick=""sendCmd('openDownloadDir')"" title=""打开下载目录"">
        <svg width=""14"" height=""14"" viewBox=""0 0 24 24"" fill=""none"" stroke=""#94A3B8"" stroke-width=""2""><path d=""M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6""/><polyline points=""15 3 21 3 21 9""/><line x1=""10"" y1=""14"" x2=""21"" y2=""3""/></svg>
      </button>
    </div>
  </div>

  <!-- Main Workspace -->
  <div class=""main"">
    <!-- Left Column -->
    <div class=""col"">
      <div class=""glass-panel drop-core"" id=""dropCore"">
        <div class=""ring-ripple""></div>
        <div class=""ring-ripple b""></div>
        <div class=""ring-halo""></div>
        <div class=""core-badge"">
          <svg width=""26"" height=""26"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""1.8"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4""/><polyline points=""17 8 12 3 7 8""/><line x1=""12"" y1=""3"" x2=""12"" y2=""15""/></svg>
        </div>
        <div class=""core-title"">拖放文件到广播舱，或按 <span class=""kbd mono"">Ctrl+V</span> 粘贴</div>
        <div class=""core-sub"">零选设备 · 一键向当前局域网所有人匿名广播</div>
        <div class=""core-btns"">
          <button class=""btn-primary"" onclick=""sendCmd('pickFiles')"">
            <svg width=""14"" height=""14"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.3""><line x1=""12"" y1=""5"" x2=""12"" y2=""19""/><line x1=""5"" y1=""12"" x2=""19"" y2=""12""/></svg>
            选择文件
          </button>
          <button class=""btn-glass"" onclick=""sendCmd('pickFolder')"">
            <svg width=""14"" height=""14"" viewBox=""0 0 24 24"" fill=""none"" stroke=""#94A3B8"" stroke-width=""2""><path d=""M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z""/></svg>
            文件夹
          </button>
          <button class=""btn-ghost"" onclick=""sendCmd('clearShare')"">清空</button>
        </div>
      </div>

      <div class=""glass-panel queue-panel"">
        <div class=""panel-head"">
          <span style=""font-weight:600;color:#E2E8F0"">本机广播队列 <span id=""shareMeta"" style=""color:#64748B;font-weight:400"">· 0 项</span></span>
          <span id=""seedState"" style=""color:#64748B"">待命</span>
        </div>
        <div class=""scroll-list"" id=""sharedList""></div>
      </div>
    </div>

    <!-- Right Column: Unified Stream -->
    <div class=""glass-panel stream-panel"">
      <div class=""stream-head"">
        <div class=""seg-tabs"">
          <button class=""seg-tab active"" id=""tab-all"" onclick=""setFilter('all')"">全部</button>
          <button class=""seg-tab"" id=""tab-file"" onclick=""setFilter('file')"">文件 <span id=""cntFile"">0</span></button>
          <button class=""seg-tab"" id=""tab-chat"" onclick=""setFilter('chat')"">聊天 <span id=""cntChat"">0</span></button>
        </div>
        <div class=""stream-tools"">
          <div class=""nick-box"">
            <span>昵称</span>
            <input id=""nickInput"" class=""nick-input"" value=""匿名"" maxlength=""24"" />
          </div>
          <button class=""act-pill"" onclick=""sendCmd('refreshDiscovery')"" title=""刷新节点"">
            <svg width=""13"" height=""13"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2""><polyline points=""23 4 23 10 17 10""/><path d=""M20.49 15a9 9 0 1 1-2.12-9.36L23 10""/></svg>
          </button>
          <button class=""btn-dl-all"" id=""btnDlAll"" onclick=""sendCmd('downloadAll')"" disabled>全部下载</button>
        </div>
      </div>

      <div class=""scroll-list"" id=""streamList""></div>

      <div class=""glass-card input-bar"">
        <input id=""chatInput"" class=""chat-input"" placeholder=""输入匿名消息，或 Ctrl+V 粘贴截图/文件广播..."" />
        <button class=""btn-primary"" style=""padding:6px 14px"" onclick=""sendChat()"">发送</button>
      </div>
    </div>
  </div>

  <!-- Bottom Telemetry Dock -->
  <div class=""glass-panel dock"">
    <div class=""dock-left"">
      <span class=""dot"" id=""dockDot"" style=""background:#22D3EE""></span>
      <span class=""dock-text"" id=""dockText"">就绪 · 6 线程并发引擎待命</span>
    </div>
    <div class=""dock-right"">
      <svg width=""88"" height=""20"" viewBox=""0 0 88 20"" fill=""none"">
        <path id=""sparkPath"" d=""M2 16 L86 16"" stroke=""#22D3EE"" stroke-width=""1.6"" stroke-linecap=""round"" stroke-linejoin=""round""/>
      </svg>
      <span class=""mono"" id=""speedText"" style=""color:#67E8F9;font-weight:600;min-width:74px;text-align:right"">0.0 MB/s</span>
      <div class=""prog-track""><div class=""prog-fill"" id=""progFill""></div></div>
      <button class=""act-pill"" id=""btnCancel"" onclick=""sendCmd('cancelDownload')"" style=""display:none;color:#FDA4AF"">取消</button>
    </div>
  </div>
</div>

<!-- Lightbox -->
<div class=""lightbox"" id=""lightbox"" onclick=""closeLightbox(event)"">
  <div class=""lb-bar"">
    <span id=""lbTitle"" style=""font-weight:600;font-size:13.5px""></span>
    <div style=""display:flex;gap:8px"">
      <button class=""btn-glass"" onclick=""copyLbImage()"">复制图片</button>
      <button class=""btn-primary"" onclick=""saveLbImage()"">保存到本地</button>
      <button class=""btn-ghost"" onclick=""closeLightbox()"">关闭 (Esc)</button>
    </div>
  </div>
  <div class=""lb-body""><img id=""lbImg"" src="""" alt="""" /></div>
</div>

<div class=""toast"" id=""toast""></div>

<script>
  const state = {
    nodeId: '',
    filter: 'all',
    shared: [],
    remote: [],
    chat: [],
    lastStreamCount: 0,
    spark: [0,0,0,0,0,0,0,0,0,0,0,0],
    lbItem: null
  };

  function post(payload) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(payload);
    }
  }
  function sendCmd(action, extra) {
    post(Object.assign({ action }, extra || {}));
  }
  function esc(s) {
    return String(s || '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/""/g,'&quot;');
  }
  function extClass(name) {
    const ext = (name.split('.').pop() || '').toLowerCase();
    if (['png','jpg','jpeg','gif','bmp','webp','heic','heif'].includes(ext)) return ['ext-img', ext.toUpperCase()];
    if (['zip','rar','7z','tar','gz'].includes(ext)) return ['ext-zip', ext.toUpperCase()];
    if (['apk','ipa','exe','msi'].includes(ext)) return ['ext-apk', ext.toUpperCase()];
    return ['ext-def', (ext || 'FILE').slice(0,4).toUpperCase()];
  }
  function isImage(name) {
    const ext = (name.split('.').pop() || '').toLowerCase();
    return ['png','jpg','jpeg','gif','bmp','webp','heic','heif'].includes(ext);
  }
  function formatTime(ts) {
    const d = new Date(ts);
    return d.toTimeString().slice(0, 5);
  }
  function showToast(msg) {
    const el = document.getElementById('toast');
    el.textContent = msg;
    el.classList.add('show');
    clearTimeout(el._t);
    el._t = setTimeout(() => el.classList.remove('show'), 2000);
  }

  function setFilter(f) {
    state.filter = f;
    ['all','file','chat'].forEach(k => {
      document.getElementById('tab-' + k).classList.toggle('active', k === f);
    });
    renderStream();
  }

  function renderShared() {
    const list = document.getElementById('sharedList');
    document.getElementById('shareMeta').textContent = '· ' + state.shared.length + ' 项';
    const seed = document.getElementById('seedState');
    if (state.shared.length === 0) {
      seed.textContent = '待命';
      seed.style.color = '#64748B';
      list.innerHTML = '<div class=""empty-state"" style=""padding:14px""><div style=""font-size:12px"">暂未广播文件，拖入即可分享</div></div>';
      return;
    }
    seed.innerHTML = '<span class=""dot"" style=""margin-right:5px""></span>广播中';
    seed.style.color = '#34D399';
    list.innerHTML = state.shared.map(f => {
      const [cls, label] = extClass(f.name);
      return `<div class=""glass-card file-row"">
        <div class=""file-left"">
          <span class=""ext-badge ${cls} mono"">${esc(label)}</span>
          <span class=""file-name"" title=""${esc(f.path)}"">${esc(f.name)}</span>
        </div>
        <div class=""file-meta mono"">
          <span>${esc(f.sizeText)}</span>
          <button class=""icon-btn-x"" onclick=""sendCmd('removeShare',{fid:'${esc(f.fid)}'})"" title=""移除"">✕</button>
        </div>
      </div>`;
    }).join('');
  }

  function renderStream() {
    const el = document.getElementById('streamList');
    document.getElementById('cntFile').textContent = state.remote.length;
    document.getElementById('cntChat').textContent = state.chat.length;
    document.getElementById('btnDlAll').disabled = state.remote.length === 0;

    const showFiles = state.filter === 'all' || state.filter === 'file';
    const showChat = state.filter === 'all' || state.filter === 'chat';

    const items = [];
    if (showFiles) {
      state.remote.forEach(r => items.push({ kind: 'file', ts: r.ts || 0, data: r }));
    }
    if (showChat) {
      state.chat.forEach(c => items.push({ kind: 'chat', ts: c.ts || 0, data: c }));
    }
    items.sort((a, b) => a.ts - b.ts);

    if (items.length === 0) {
      el.innerHTML = `<div class=""empty-state"">
        <svg width=""28"" height=""28"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""1.5""><circle cx=""12"" cy=""12"" r=""2""/><path d=""M16.24 7.76a6 6 0 0 1 0 8.49m-8.48-.01a6 6 0 0 1 0-8.49m11.31-2.82a10 10 0 0 1 0 14.14m-14.14 0a10 10 0 0 1 0-14.14""/></svg>
        <div style=""font-size:12px"">等待局域网广播 · 收到文件或消息将实时出现在这里</div>
      </div>`;
      return;
    }

    const html = items.map(it => {
      if (it.kind === 'file') {
        const r = it.data;
        const url = `http://${r.ip}:${r.port}/file/${encodeURIComponent(r.fid)}`;
        if (isImage(r.name)) {
          const rJson = esc(JSON.stringify({ fid: r.fid, ip: r.ip, port: r.port, name: r.name, url }));
          return `<div class=""glass-card img-card"">
            <div class=""img-card-head"">
              <div class=""file-left"">
                <span class=""dot"" style=""background:#22D3EE;flex-shrink:0""></span>
                <span class=""file-name"">${esc(r.name)}</span>
                <span class=""mono"" style=""font-size:11px;color:#64748B;flex-shrink:0"">${esc(r.sizeText)}</span>
              </div>
              <div class=""img-actions"">
                <button class=""act-pill"" onclick='openLightbox(${rJson})'>预览</button>
                <button class=""act-pill copy"" onclick=""sendCmd('copyImage',{fid:'${esc(r.fid)}',ip:'${esc(r.ip)}',port:${r.port},name:'${esc(r.name)}'})"">复制</button>
                <button class=""act-pill save"" onclick=""sendCmd('downloadOne',{fid:'${esc(r.fid)}',ip:'${esc(r.ip)}',port:${r.port},name:'${esc(r.name)}'})"">保存</button>
              </div>
            </div>
            <div class=""thumb-wrap"" onclick='openLightbox(${rJson})'>
              <img src=""${url}"" loading=""lazy"" alt=""${esc(r.name)}"" onerror=""this.parentElement.style.display='none'"" />
            </div>
          </div>`;
        }
        const [cls, label] = extClass(r.name);
        return `<div class=""glass-card file-row"">
          <div class=""file-left"">
            <span class=""ext-badge ${cls} mono"">${esc(label)}</span>
            <div style=""min-width:0"">
              <div class=""file-name"">${esc(r.name)}</div>
              <div class=""mono"" style=""font-size:11px;color:#64748B"">${esc(r.sizeText)}</div>
            </div>
          </div>
          <button class=""btn-glass"" style=""padding:5px 12px;font-size:11.5px"" onclick=""sendCmd('downloadOne',{fid:'${esc(r.fid)}',ip:'${esc(r.ip)}',port:${r.port},name:'${esc(r.name)}'})"">下载</button>
        </div>`;
      } else {
        const c = it.data;
        const self = c.senderId === state.nodeId;
        const bodyB64 = btoa(unescape(encodeURIComponent(c.text || '')));
        return `<div class=""chat-row ${self ? 'self' : ''}"">
          <div class=""chat-bubble ${self ? 'self' : 'other'}"">
            <div class=""chat-meta"">
              <span class=""chat-sender"">${esc(c.senderName || '匿名')}${self ? ' (我)' : ''} · <span class=""mono"" style=""color:#64748B;font-weight:400"">${formatTime(c.ts)}</span></span>
              <span class=""chat-copy"" onclick=""copyB64('${bodyB64}')"">复制</span>
            </div>
            <div>${esc(c.text)}</div>
          </div>
        </div>`;
      }
    }).join('');

    const prevTop = el.scrollTop;
    const wasAtBottom = el.scrollHeight - prevTop - el.clientHeight < 80;
    const hadNewItems = items.length > state.lastStreamCount;
    const wasEmpty = state.lastStreamCount === 0;
    state.lastStreamCount = items.length;
    el.innerHTML = html;
    if (wasEmpty || (wasAtBottom && hadNewItems)) {
      el.scrollTop = el.scrollHeight;
    } else {
      el.scrollTop = prevTop;
    }
  }

  function copyB64(b64) {
    const text = decodeURIComponent(escape(atob(b64)));
    sendCmd('copyText', { text });
    showToast('已复制正文内容');
  }

  function openLightbox(item) {
    state.lbItem = item;
    document.getElementById('lbTitle').textContent = item.name;
    document.getElementById('lbImg').src = item.url;
    document.getElementById('lightbox').classList.add('open');
  }
  function closeLightbox(e) {
    if (!e || e.target.id === 'lightbox' || !e.target.closest('.lb-body img')) {
      document.getElementById('lightbox').classList.remove('open');
    }
  }
  function copyLbImage() {
    if (state.lbItem) sendCmd('copyImage', state.lbItem);
  }
  function saveLbImage() {
    if (state.lbItem) { sendCmd('downloadOne', state.lbItem); closeLightbox(); }
  }

  function sendChat() {
    const inp = document.getElementById('chatInput');
    const text = inp.value;
    if (!text.trim()) return;
    inp.value = '';
    const nick = document.getElementById('nickInput').value;
    sendCmd('sendChat', { nick, text });
  }

  function updateSpark(mbps) {
    state.spark.shift();
    state.spark.push(mbps);
    const max = Math.max(10, ...state.spark);
    const pts = state.spark.map((v, i) => {
      const x = 2 + (i * 84) / (state.spark.length - 1);
      const y = 17 - (v / max) * 14;
      return (i === 0 ? 'M' : 'L') + x.toFixed(1) + ' ' + y.toFixed(1);
    }).join(' ');
    document.getElementById('sparkPath').setAttribute('d', pts);
  }

  // Events
  document.getElementById('chatInput').addEventListener('keydown', e => {
    if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); sendChat(); }
  });
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape') closeLightbox();
  });
  document.addEventListener('paste', e => {
    const active = document.activeElement;
    const hasFiles = e.clipboardData && e.clipboardData.files && e.clipboardData.files.length > 0;
    if (hasFiles || (active !== document.getElementById('chatInput') && active !== document.getElementById('nickInput'))) {
      e.preventDefault();
      sendCmd('pasteClipboard');
    }
  });

  // Drag & drop across whole window
  const core = document.getElementById('dropCore');
  window.addEventListener('dragover', e => { e.preventDefault(); core.classList.add('dragover'); });
  window.addEventListener('dragleave', e => { if (!e.relatedTarget) core.classList.remove('dragover'); });
  window.addEventListener('drop', e => {
    e.preventDefault();
    core.classList.remove('dragover');
    if (e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length > 0) {
      if (window.chrome && window.chrome.webview && window.chrome.webview.postMessageWithAdditionalObjects) {
        window.chrome.webview.postMessageWithAdditionalObjects({ action: 'dropFiles' }, Array.from(e.dataTransfer.files));
      }
    }
  });

  // Receive updates from C#
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', ev => {
      const msg = ev.data;
      if (!msg || !msg.type) return;
      if (msg.type === 'init') {
        state.nodeId = msg.nodeId || '';
        document.getElementById('nickInput').value = msg.defaultNick || '匿名';
        document.getElementById('subMeta').textContent = `UDP DISCOVERY · 6x TCP · PORT ${msg.port || 45679}`;
        document.getElementById('dirLabel').textContent = msg.dirShort || 'Downloads';
        document.getElementById('peerCount').textContent = msg.peerCount || 0;
        state.shared = msg.shared || [];
        state.remote = msg.remote || [];
        state.chat = msg.chat || [];
        renderShared();
        renderStream();
      } else if (msg.type === 'shared') {
        state.shared = msg.items || [];
        renderShared();
      } else if (msg.type === 'remote') {
        state.remote = msg.items || [];
        renderStream();
      } else if (msg.type === 'chat') {
        state.chat = msg.items || [];
        renderStream();
      } else if (msg.type === 'peers') {
        document.getElementById('peerCount').textContent = msg.count || 0;
      } else if (msg.type === 'dir') {
        document.getElementById('dirLabel').textContent = msg.dirShort || 'Downloads';
      } else if (msg.type === 'progress') {
        document.getElementById('dockText').textContent = msg.text || '';
        document.getElementById('speedText').textContent = msg.speedText || '0.0 MB/s';
        document.getElementById('progFill').style.width = (msg.pct || 0) + '%';
        document.getElementById('btnCancel').style.display = msg.active ? '' : 'none';
        document.getElementById('dockDot').style.background = msg.active ? '#34D399' : '#22D3EE';
        updateSpark(msg.mbps || 0);
      } else if (msg.type === 'toast') {
        showToast(msg.text || '');
      } else if (msg.type === 'decodeToPng') {
        const img = new Image();
        img.onload = () => {
          try {
            const cv = document.createElement('canvas');
            cv.width = img.naturalWidth || img.width;
            cv.height = img.naturalHeight || img.height;
            const ctx = cv.getContext('2d');
            ctx.drawImage(img, 0, 0);
            const pngUrl = cv.toDataURL('image/png');
            const comma = pngUrl.indexOf(',');
            sendCmd('clipboardPngBase64', { ok: true, name: msg.name, base64: comma >= 0 ? pngUrl.slice(comma + 1) : '' });
          } catch (err) {
            sendCmd('clipboardPngBase64', { ok: false, name: msg.name, error: String(err) });
          }
        };
        img.onerror = () => {
          sendCmd('clipboardPngBase64', { ok: false, name: msg.name, error: '当前系统不支持解码此图片格式' });
        };
        img.src = msg.dataUrl || '';
      }
    });
    sendCmd('ready');
  }
</script>
</body>
</html>";
        }
    }
}
