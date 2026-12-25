using System.Linq;
using System.Runtime.InteropServices;
using NumVec2 = System.Numerics.Vector2;
using POE2Overlay.Core;
using POE2Overlay.Core.Game;
using POE2Overlay.App.Config;
using POE2Overlay.App.Native;
using POE2Overlay.App.Navigation;
using POE2Overlay.App.Web;

namespace POE2Overlay.App;

/// <summary>Keys, clicks on the overlay's own widgets, notices and the panel. Nothing here is ever sent to the game.</summary>
public sealed partial class RadarApp
{
    /// <summary>
    /// Per-frame click-through toggle. The overlay captures clicks (click-through OFF) only while the
    /// overlay is active (PoE2 foreground) AND the cursor is currently over a legend row. In every
    /// other case — overlay hidden, PoE2 not foreground, or the map closed (legend empty) — it stays
    /// click-through so we never eat the user's game clicks. Reads only the cursor; sends nothing.
    /// </summary>
    private void UpdateClickThrough(bool active)
    {
        var overWidget = active
                         && _renderer.LegendRowRects.Count > 0
                         && OverlayNative.GetCursorPos(out var pt)
                         && HitTestWidget(ScreenToClientPoint(pt)) is not null;
        _window.SetClickThrough(!overWidget);
    }

    /// <summary>Advance the menu animation: it opens while the cursor rests on it (read only) or while its list is pinned.</summary>
    private (float Open, float Drop) StepNavMenu(bool active)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var seconds = (float)((now - _navStepAt) / (double)System.Diagnostics.Stopwatch.Frequency);
        _navStepAt = now;
        var hovered = false;
        if (active && _renderer.LegendRowRects.Any(r => r.Action == "menu-toggle") && OverlayNative.GetCursorPos(out var pt))
        {
            var (x, y) = ScreenToClientPoint(pt);
            var r = _renderer.NavRect;
            hovered = x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }
        return _navMotion.Step(hovered, _navMenuExpanded, seconds);
    }

    /// <summary>Convert a screen-space cursor point to the overlay window's client coords.</summary>
    private (int X, int Y) ScreenToClientPoint(OverlayNative.POINT screen)
    {
        var p = screen;
        OverlayNative.ScreenToClient(_window.Handle, ref p);
        return (p.X, p.Y);
    }

    /// <summary>
    /// Hit-test a client-space point against the renderer's navigation-menu rects. Returns the
    /// matched Action string (e.g. "menu-toggle", "corner:TopRight", "target:e:123") or null if the
    /// point is over no widget rect. LegendRowRects are in overlay client pixels (D2D renders at
    /// 96 DPI into a DIB sized to the game window's physical client rect, so 1 DIP == 1 device
    /// pixel == 1 client pixel), the same space ScreenToClient yields.
    /// </summary>
    private string? HitTestWidget((int X, int Y) p)
    {
        foreach (var (rect, action) in _renderer.LegendRowRects)
            if (p.X >= rect.Left && p.X < rect.Right && p.Y >= rect.Top && p.Y < rect.Bottom)
                return action;
        return null;
    }

    /// <summary>
    /// WM_LBUTTONDOWN handler (wired to <see cref="OverlayWindow.OnClientClick"/>): dispatch the
    /// click on the navigation-menu widget. "menu-toggle" flips the dropdown; "corner:X" pins the
    /// widget to that screen corner (persisted); "target:&lt;id&gt;" toggles that nav target's selection;
    /// "mono-collapse" collapses/expands the nearby-monolith reward panel (persisted); "exp-full" flips the Grand
    /// Expedition panel between compact and full list (persisted).
    /// Client coords arrive directly from the window, in the same space as LegendRowRects. Purely
    /// local UI — nothing is ever sent to the game.
    /// </summary>
    private void OnOverlayClick(int clientX, int clientY)
    {
        var action = HitTestWidget((clientX, clientY));
        if (action is null) return;

        if (action == "menu-toggle")
        {
            _navMenuExpanded = !_navMenuExpanded;
        }
        else if (action.StartsWith("corner:", StringComparison.Ordinal))
        {
            _settings.NavMenuCorner = action.Substring("corner:".Length);
            _settings.Save();
        }
        else if (action.StartsWith("target:", StringComparison.Ordinal))
        {
            TogglePathTarget(action.Substring("target:".Length));
        }
        else if (action == "mono-collapse")
        {
            _settings.Monoliths.PanelCollapsed = !_settings.Monoliths.PanelCollapsed;
            _settings.Save();   // persist so the panel stays as the user left it across restarts
        }
        else if (action == "exp-full")
        {
            // Grand Expedition panel header: compact (top line + remnants needing action) ↔ full list. Persisted.
            _settings.ExpeditionPlanner.PanelFullList = !_settings.ExpeditionPlanner.PanelFullList;
            _settings.Save();
        }
        else if (action == "exchange-collapse")
        {
            // X on the card collapses it to a small "expand" tab pinned to the exchange window; clicking the
            // tab expands it again. Persisted so it stays as the user left it.
            _settings.CurrencyExchange.Collapsed = !_settings.CurrencyExchange.Collapsed;
            _settings.Save();
        }
    }

    /// <summary>Poll overlay hotkeys: F9 quit, F3 control panel, F5/F7 path targets.
    /// Map calibration is web-config-only (no in-game keys, to avoid accidental presses).</summary>
    private void HandleHotkeys()
    {
        // F9 quits the overlay (besides the tray-icon Exit).
        if (Down(0x78)) { Console.WriteLine("\nF9 — exiting."); RequestShutdown(); }

        // F3 brings the control panel (never F12: that is the Steam screenshot key) to the front — only while PoE2 is the foreground window (debounced).
        // Purely shows a window; sends nothing to the game.
        if (Down(FeatureToggles.PanelVk) && DateTime.UtcNow >= _nextBrowserAt
            && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd)
        {
            _nextBrowserAt = DateTime.UtcNow.AddMilliseconds(800);
            OpenDashboard();
        }

        // Price-unit cycle (default F11, HoverPrice.UnitHotkey; 0 = off): the next of PriceBook.Units for every
        // price chip. Foreground-gated + debounced; persisted; a short toast confirms the new unit. Draw-only.
        var unitVk = _settings.HoverPrice.UnitHotkey;
        if (unitVk > 0 && Down(unitVk) && DateTime.UtcNow >= _nextUnitKeyAt
            && _gameHwnd != 0 && GetForegroundWindow() == _gameHwnd)
        {
            _nextUnitKeyAt = DateTime.UtcNow.AddMilliseconds(350);
            var units = Pricing.PriceBook.Units;
            var cur = Array.IndexOf(units, Pricing.PriceBook.NormalizeUnit(_settings.HoverPrice.PriceUnit));
            var next = units[(cur + 1) % units.Length];
            _settings.HoverPrice.PriceUnit = next;
            _priceBook.Unit = next;
            _settings.Save();
            _toastText = $"Prices in {Pricing.PriceBook.UnitName(next)}";
            _toastUntilUtc = DateTime.UtcNow.AddMilliseconds(1600);
            Console.WriteLine($"\nPrice unit: {next}");
        }

        HandleToolKeys();
        HandleReportKey();

        // F5 adds the nearest not-yet-selected landmark to the path selection; F7 clears it.
        // Both debounced.
        if (DateTime.UtcNow >= _nextPathKeyAt)
        {
            if (Down(AddNearestVk))
            {
                AddNearestPathTarget();
                _nextPathKeyAt = DateTime.UtcNow.AddMilliseconds(300);
            }
            else if (Down(ClearPathsVk))
            {
                ClearPathTargets();
                _nextPathKeyAt = DateTime.UtcNow.AddMilliseconds(300);
            }
        }

        // Atlas tile inspector: F10 = dump the tile under the cursor (map/content/biome/flags) as an
        // on-atlas tooltip so you can see what to set as a web-UI filter.
        if (Down(0x79) && DateTime.UtcNow >= _nextInspectAt) // F10
        {
            _nextInspectAt = DateTime.UtcNow.AddMilliseconds(250);
            AtlasRoutePick();
        }

        HandleToggleHotkeys();
    }

    private bool _toolKeyDown;

    /// <summary>F2 opens the price check of the item under the mouse, F6 the menu of saved searches; the same key closes them. Only with the game,
    /// or one of those windows, in front.</summary>
    private void HandleToolKeys()
    {
        var pc = _settings.PriceCheck; var rx = _settings.RegexMenu;
        bool price = pc is { Enabled: true, Hotkey: > 0 } && Down(pc.Hotkey), regex = rx is { Enabled: true, Hotkey: > 0 } && Down(rx.Hotkey);
        if (!price && !regex) { _toolKeyDown = false; return; }
        if (_toolKeyDown || _tools == null || _gameHwnd == 0) return;
        _toolKeyDown = true;
        if (GetForegroundWindow() != _gameHwnd && !_tools.HasFocus) return;
        if (price) _tools.PriceKey(_gameHwnd, _window.Width, _window.Height, ScreenToClientPoint); else _tools.RegexKey(_gameHwnd);
    }

    private void ShowToast(string text) => ShowToast(text, 1600);
    private void ShowToast(string text, int milliseconds)
    {
        _toastText = text;
        _toastUntilUtc = DateTime.UtcNow.AddMilliseconds(milliseconds);
        Console.WriteLine("\n" + text);
    }

    /// <summary>User-bound feature toggle hotkeys (<see cref="RadarSettings.ToggleHotkeys"/>, edited in the
    /// dashboard Hotkeys tab). Edge-triggered on the key going down with EXACTLY the bound Ctrl/Alt/Shift state,
    /// only while PoE2 is the foreground window. Flips the <see cref="FeatureToggles"/> feature, persists, and
    /// toasts "&lt;Feature&gt;: ON/OFF". Side effects (landmark invalidation, atlas re-solve, …) follow from the
    /// overlay's per-tick settings diffing, same as a dashboard edit. Built-in F-keys are rejected by the API.
    /// HOLD features (<see cref="FeatureToggles.Feature.IsHold"/>) are level-triggered instead: on while the key is down,
    /// released otherwise (and whenever PoE2 loses focus) — no toast, nothing persisted.</summary>
    private void HandleToggleHotkeys()
    {
        var binds = _settings.ToggleHotkeys;   // replaced wholesale by the API, never mutated → safe to iterate
        HashSet<string>? holdDown = null;
        void ReleaseHolds()
        {
            foreach (var hf in FeatureToggles.All)
                if (hf.IsHold && (holdDown is null || !holdDown.Contains(hf.Id)) && hf.Get(_settings)) hf.Set(_settings, false);
        }
        if (binds is null || binds.Count == 0) { _toggleKeysHeld.Clear(); ReleaseHolds(); return; }
        if (_gameHwnd == 0 || GetForegroundWindow() != _gameHwnd) { _toggleKeysHeld.Clear(); ReleaseHolds(); return; }

        bool ctrl = Down(0x11), alt = Down(0x12), shift = Down(0x10);
        foreach (var h in binds)
        {
            if (h is null || h.Vk <= 0) continue;
            var key = $"{h.FeatureId}|{h.Vk}|{h.Ctrl}|{h.Alt}|{h.Shift}";
            var pressed = Down(h.Vk) && ctrl == h.Ctrl && alt == h.Alt && shift == h.Shift;
            if (FeatureToggles.TryGet(h.FeatureId) is { IsHold: true } hold)
            {
                if (pressed)
                {
                    (holdDown ??= new(StringComparer.OrdinalIgnoreCase)).Add(hold.Id);
                    if (!hold.Get(_settings)) hold.Set(_settings, true);
                }
                continue;   // level-triggered: no edge / debounce / toast / save
            }
            if (!pressed) { _toggleKeysHeld.Remove(key); continue; }
            if (!_toggleKeysHeld.Add(key)) continue;            // still held from a previous frame
            if (DateTime.UtcNow < _nextFeatureToggleAt) continue;
            _nextFeatureToggleAt = DateTime.UtcNow.AddMilliseconds(200);

            if (FeatureToggles.TryGet(h.FeatureId) is not { } f) continue;
            if (f.IsAction)
            {
                f.Set(_settings, true);   // one-shot: nothing to persist
                ShowToast(f.Name);
                continue;
            }
            var on = !f.Get(_settings);
            f.Set(_settings, on);
            _settings.Save();
            ShowToast($"{f.Name}: {(on ? "ON" : "OFF")}");
        }
        ReleaseHolds();
    }

    /// <summary>Show the control panel (F3 / tray): its own window, or the default browser when WebView2 is
    /// missing or the radar runs with --no-panel. Nothing is sent to the game.</summary>
    private void OpenDashboard()
    {
        if (_panel is { Available: true }) { _panel.Show(); return; }
        var url = $"http://localhost:{_settings.ApiPort}/";
        try
        {
            Console.WriteLine($"F3 — opening {url}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { Console.Error.WriteLine($"Open dashboard failed: {ex.Message}"); }
    }

    private void OpenPanelAt(string page)
    {
        var url = $"http://localhost:{_settings.ApiPort}/#{page}";
        if (_panel is { Available: true }) { _panel.Navigate(url); _panel.Show(); } else PanelWindow.OpenInBrowser(url);
    }
}
