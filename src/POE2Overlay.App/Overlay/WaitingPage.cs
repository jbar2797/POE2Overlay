using System.Net;

namespace POE2Overlay.App;

/// <summary>The panel's page before the game is attached (no API server yet, so it is fully inline).</summary>
internal static class WaitingPage
{
    public static string Html(string title, string help, bool offerElevate, bool offerSkip = false) => Page
        .Replace("%title%", WebUtility.HtmlEncode(title))
        .Replace("%help%", WebUtility.HtmlEncode(help))
        .Replace("%elevate%", offerElevate ? "<button class=\"main\" onclick=\"chrome.webview.postMessage('elevate')\">Reopen as administrator</button>" : offerSkip ? "<button onclick=\"chrome.webview.postMessage('skip')\">Not now</button>" : "");

    private const string Page = """
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>POE2Overlay</title>
<style>
  :root{color-scheme:dark}
  body{margin:0;height:100vh;display:grid;place-content:center;justify-items:start;gap:12px;padding:0 48px;
    background:#0e1114;color:#e7ebec;font:16px/1.5 "Segoe UI",system-ui,sans-serif;user-select:none}
  svg{width:72px;height:72px;margin-bottom:8px}
  /* The light breathes at the pace the radar looks for the game (every 5 s, Program.cs). */
  .light{animation:look 5s cubic-bezier(.45,0,.15,1) infinite}
  @keyframes look{0%,100%{opacity:1}50%{opacity:.3}}
  @media (prefers-reduced-motion:reduce){.light{animation:none}}
  h1{margin:0;font-size:26px;font-weight:600;line-height:1.2}
  p{margin:0;max-width:52ch;color:#98a2a8}
  div{display:flex;gap:8px;margin-top:12px}
  button{font:inherit;min-height:40px;padding:8px 16px;border-radius:4px;border:1px solid #6a7881;background:none;color:#e7ebec;cursor:pointer}
  button:hover{background:#1f262b} button.main{background:#6fc1d6;border-color:#6fc1d6;color:#07171d;font-weight:600}
  button.main:hover{background:#a0dceb} :focus-visible{outline:2px solid #6fc1d6;outline-offset:2px}
</style></head><body>
<svg viewBox="16 16 224 224" aria-hidden="true">
  <path d="M231.37 90.38A110 110 0 0 1 201.60 209.75L180.19 185.97A78 78 0 0 0 201.30 101.32ZM196.78 209.97A107 107 0 0 1 87.92 227.21L96.16 206.81A85 85 0 0 0 182.64 193.11ZM76.00 218.07A104 104 0 0 1 24.06 124.37L38.05 124.86A90 90 0 0 0 83.00 205.94ZM28.53 110.46A101 101 0 0 1 96.79 31.94L98.95 38.60A94 94 0 0 0 35.43 111.68Z" fill="#e7ebec"/>
  <path class="light" d="M128.00 16.00A112 112 0 0 1 226.89 75.42L189.81 95.14A70 70 0 0 0 128.00 58.00Z" fill="#6fc1d6"/>
  <path d="M117 95h22v22h22v22h-22v22h-22v-22h-22v-22h22Z" fill="#6fc1d6"/>
</svg>
<h1>%title%</h1>
<p id="help" role="status">%help%</p>
<div>%elevate%<button onclick="chrome.webview.postMessage('quit')">Exit</button></div>
</body></html>
""";
}
