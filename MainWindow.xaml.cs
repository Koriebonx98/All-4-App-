using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace All4
{
    public partial class MainWindow : Window
    {
        private static readonly object _initLock = new object();
        private static Task _webViewInitTask;
        private const string StartUrl = "https://www.channel4.com/"; // or channel4.com
        private string _userDataFolder;
        private bool _isFullscreenLook = true;
        private bool _useDisableGpuFlag = false;

        // Simple host-based ad blocklist (extend as needed)
        private readonly string[] _adHosts = new[]
        {
            "doubleclick.net",
            "googlesyndication.com",
            "googleadservices.com",
            "adservice.google.com",
            "adservice.google.co",
            "adsafeprotected.com",
            "adnxs.com",
            "ads.yahoo.com",
            "adform.net",
            "adroll.com",
            "taboola.com",
            "outbrain.com",
            "criteo.com",
            "pubmatic.com",
            "rubiconproject.com",
            "openx.net",
            "indexexchange.com",
            "amazon-adsystem.com",
            "adsystem.com",
            "adsrvr.org",
            "scorecardresearch.com",
            "adserver",
            "ads.",
            // include the example the logs showed
            "2cnt.net"
        };

        // Lightweight in-memory filter structures (populated at startup)
        private readonly HashSet<string> _exactHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _domainSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Regex> _regexRules = new List<Regex>();
        private readonly List<string> _cosmeticSelectors = new List<string>();
        private readonly HashSet<string> _allowlistHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // default allowlist for common CDNs/streaming hosts to avoid breaking DASH segments
            "akamaized.net",
            "akamaitechnologies.com",
            "cloudfront.net",
            "amazonaws.com"
        };

        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            Unloaded += MainWindow_Unloaded;
        }

        private void MainWindow_Unloaded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (webView?.CoreWebView2 != null)
                {
                    // detach handlers to avoid leaks
                    webView.CoreWebView2.PermissionRequested -= CoreWebView2_PermissionRequested;
                    webView.CoreWebView2.WebResourceRequested -= CoreWebView2_WebResourceRequested;
                }

                (webView as IDisposable)?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Unload cleanup error: {ex}");
            }
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                // Prepare persistent user data folder for WebView2
                _userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "All4", "WebView2UserData");
                Directory.CreateDirectory(_userDataFolder);

                // Ensure a filters file exists so users can edit/extend rules
                var filtersPath = Path.Combine(_userDataFolder, "filters.txt");
                if (!File.Exists(filtersPath))
                {
                    // Minimal starter filters (includes the user's ||2cnt.net^ example)
                    var defaultFilters = @"
! Host blocking
||2cnt.net^
||doubleclick.net^
||googlesyndication.com^

! Cosmetic rules
##[id*='ad']
##[class*='ad-']
##[class*='ads-']
##[class*='advert']
##.adslot
##.ad-container
##.ad-banner
";
                    try { File.WriteAllText(filtersPath, defaultFilters, Encoding.UTF8); } catch { }
                }

                // Load filters into memory (non-blocking, but do it before init so injection is ready)
                LoadFiltersFromFile(Path.Combine(_userDataFolder, "filters.txt"));

                // Start with a fullscreen look but allow switching (not TopMost, show in taskbar)
                EnterFullscreenLook();

                // Initialize WebView2 (single init semantics)
                await EnsureWebViewInitializedAsync();

                // Navigate after initialization
                if (webView?.CoreWebView2 != null)
                {
                    webView.CoreWebView2.Navigate(StartUrl);
                }
                else
                {
                    MessageBox.Show("WebView2 failed to initialize.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Initialization failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        #region Fullscreen look (switchable)

        private void EnterFullscreenLook()
        {
            // Show in taskbar and do not force TopMost so user can Alt+Tab to other apps
            this.ShowInTaskbar = true;
            this.Topmost = false;

            // Borderless and maximized
            this.WindowStyle = WindowStyle.None;
            this.ResizeMode = ResizeMode.NoResize;
            this.WindowState = WindowState.Maximized;
            _isFullscreenLook = true;
        }

        private void ExitFullscreenLook()
        {
            this.WindowStyle = WindowStyle.SingleBorderWindow;
            this.ResizeMode = ResizeMode.CanResize;
            this.WindowState = WindowState.Normal;
            this.ShowInTaskbar = true;
            this.Topmost = false;
            _isFullscreenLook = false;
        }

        #endregion

        #region WebView2 initialization & recreation

        private async Task EnsureWebViewInitializedAsync()
        {
            if (webView?.CoreWebView2 != null)
                return;

            Task initTask;
            lock (_initLock)
            {
                if (_webViewInitTask == null)
                    _webViewInitTask = InitializeWebViewAsync(_useDisableGpuFlag);
                initTask = _webViewInitTask;
            }

            await initTask;
        }

        private async Task InitializeWebViewAsync(bool disableGpuFlag)
        {
            if (webView?.CoreWebView2 != null)
                return;

            // Build additional args: autoplay + optional GPU disable
            string additionalArgs = "--autoplay-policy=no-user-gesture-required";
            if (disableGpuFlag)
                additionalArgs += " --disable-gpu";

            var options = new CoreWebView2EnvironmentOptions(additionalArgs);

            CoreWebView2Environment env;
            try
            {
                env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder, options);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CreateAsync failed: {ex}");
                throw;
            }

            try
            {
                await webView.EnsureCoreWebView2Async(env);

                // Helpful defaults for playback and UX
                webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
                webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;

                // Permission handling (adjust as needed)
                webView.CoreWebView2.PermissionRequested += CoreWebView2_PermissionRequested;

                // Navigation diagnostics
                webView.CoreWebView2.FrameNavigationCompleted += (s, e) =>
                {
                    Debug.WriteLine($"Navigation completed: success={e.IsSuccess}");
                };

                // Setup ad-blocking hooks and document scripts
                SetupAdBlocking();

                Debug.WriteLine($"WebView2 initialized (disable-gpu={disableGpuFlag})");
            }
            catch (COMException comEx)
            {
                Debug.WriteLine($"EnsureCoreWebView2Async COMException: {comEx.Message}");
                if (webView.CoreWebView2 != null) return;
                throw;
            }
        }

        private void CoreWebView2_PermissionRequested(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            // Allow camera/mic if requested by the site; otherwise leave default
            if (e.PermissionKind == CoreWebView2PermissionKind.Camera ||
                e.PermissionKind == CoreWebView2PermissionKind.Microphone)
            {
                e.State = CoreWebView2PermissionState.Allow;
            }
        }

        #endregion

        #region Ad blocking

        /// <summary>
        /// Sets up a simple ad-blocking strategy:
        /// 1) Intercepts web resource requests and returns an empty 403 response for known ad hosts/patterns.
        /// 2) Injects a document script to remove/hide common ad elements and block iframes by selector.
        /// Note: This is a lightweight approach and not a full-featured adblocker. Extend lists/selectors as needed.
        /// </summary>
        private void SetupAdBlocking()
        {
            try
            {
                if (webView?.CoreWebView2 == null)
                    return;

                // Add a broad filter so we can inspect requests; keep it broad but be mindful of performance
                webView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                webView.CoreWebView2.WebResourceRequested += CoreWebView2_WebResourceRequested;

                // Build cosmetic CSS from loaded selectors
                var cosmeticCss = BuildCosmeticCss();
                var cosmeticScript = string.Empty;
                if (!string.IsNullOrEmpty(cosmeticCss))
                {
                    cosmeticScript = $@"
(function() {{
    try {{
        var css = `{EscapeForJsTemplate(cosmeticCss)}`;
        var style = document.createElement('style');
        style.type = 'text/css';
        style.appendChild(document.createTextNode(css));
        (document.documentElement || document.head || document.body).appendChild(style);
    }} catch(e){{}}
}})();
";
                }

                // Existing mutation observer script (keeps your original behavior) extended slightly
                var adBlockScript = @"
(function() {
    try {
        // Simple CSS to hide common ad containers (kept for compatibility)
        var css2 = `
            [id*='ad'], [class*='ad-'], [class*='ads-'], [class*='advert'], .adslot, .ad-container, .ad-banner, iframe[src*='ads'], iframe[src*='doubleclick'] {
                display: none !important;
                visibility: hidden !important;
                width: 0 !important;
                height: 0 !important;
                overflow: hidden !important;
            }
        `;
        var style2 = document.createElement('style');
        style2.type = 'text/css';
        style2.appendChild(document.createTextNode(css2));
        (document.documentElement || document.head || document.body).appendChild(style2);

        // Observe DOM mutations and remove ad nodes that appear later
        var observer = new MutationObserver(function(mutations) {
            mutations.forEach(function(m) {
                m.addedNodes && m.addedNodes.forEach(function(node) {
                    try {
                        if (!(node instanceof HTMLElement)) return;
                        var id = (node.id || '').toLowerCase();
                        var cls = (node.className || '').toLowerCase();
                        var src = (node.src || '').toLowerCase();
                        if (id.includes('ad') || cls.includes('ad') || cls.includes('advert') || src.includes('ads') || src.includes('doubleclick')) {
                            node.remove();
                        }
                        // remove iframes that look like ads
                        if (node.tagName === 'IFRAME') {
                            var s = node.getAttribute('src') || '';
                            if (s.toLowerCase().includes('ads') || s.toLowerCase().includes('doubleclick')) node.remove();
                        }
                    } catch(e) {}
                });
            });
        });
        observer.observe(document.documentElement || document, { childList: true, subtree: true });
    } catch(e) {}
})();
";

                var combined = cosmeticScript + adBlockScript;
                webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(combined);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SetupAdBlocking error: {ex}");
            }
        }

        private static string EscapeForJsTemplate(string s)
        {
            return s.Replace("`", "\\`").Replace("${", "\\${");
        }

        private void CoreWebView2_WebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                var uri = e.Request?.Uri;
                if (string.IsNullOrEmpty(uri))
                    return;

                if (IsAdUri(uri))
                {
                    // Best-effort: allow same-origin streaming media (common DASH/ISM patterns) to avoid breaking playback
                    try
                    {
                        var u = new Uri(uri);
                        var path = (u.AbsolutePath ?? string.Empty).ToLowerInvariant();

                        // Determine top-level host if possible (Referer or webview source)
                        string topLevelHost = null;
                        try
                        {
                            var referer = e.Request.Headers.GetHeader("Referer");
                            if (!string.IsNullOrEmpty(referer))
                            {
                                var r = new Uri(referer);
                                topLevelHost = r.Host.ToLowerInvariant();
                            }
                        }
                        catch { }

                        if (string.IsNullOrEmpty(topLevelHost))
                        {
                            try
                            {
                                var src = webView?.CoreWebView2?.Source;
                                if (!string.IsNullOrEmpty(src))
                                {
                                    var s = new Uri(src);
                                    topLevelHost = s.Host.ToLowerInvariant();
                                }
                            }
                            catch { }
                        }

                        if (!string.IsNullOrEmpty(topLevelHost) &&
                            (u.Host.EndsWith(topLevelHost, StringComparison.OrdinalIgnoreCase) ||
                             topLevelHost.EndsWith(u.Host, StringComparison.OrdinalIgnoreCase)))
                        {
                            if (path.EndsWith(".mp4") || path.EndsWith(".m3u8") || path.Contains("/dash/") || path.Contains(".ism/"))
                            {
                                // allow media segments from same origin
                                return;
                            }
                        }

                        // Respect allowlist hosts explicitly
                        if (IsAllowlistedHost(u.Host))
                            return;
                    }
                    catch { /* ignore and proceed to block */ }

                    // Return an empty response with 403 to block the resource
                    try
                    {
                        var env = webView.CoreWebView2.Environment;
                        var emptyBytes = Encoding.UTF8.GetBytes(string.Empty);
                        var ms = new MemoryStream(emptyBytes);
                        // Create a minimal response indicating blocked content
                        e.Response = env.CreateWebResourceResponse(ms, 403, "Blocked", "Content-Type: text/plain");
                        Debug.WriteLine($"Blocked: {uri}");
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Failed to create blocked response: {ex}");
                        // As a fallback, try to cancel by setting a tiny empty response
                        try
                        {
                            var env = webView.CoreWebView2.Environment;
                            var ms = new MemoryStream(Encoding.UTF8.GetBytes(string.Empty));
                            e.Response = env.CreateWebResourceResponse(ms, 204, "No Content", "Content-Type: text/plain");
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WebResourceRequested handler error: {ex}");
            }
        }

        private bool IsAdUri(string uri)
        {
            try
            {
                var u = new Uri(uri);
                var host = (u.Host ?? string.Empty).ToLowerInvariant();
                var path = (u.AbsolutePath ?? string.Empty).ToLowerInvariant();

                // Allowlist check first
                if (IsAllowlistedHost(host))
                    return false;

                // Host-based checks (simple contains)
                foreach (var adHost in _adHosts)
                {
                    if (host.Contains(adHost))
                        return true;
                }

                // Exact hosts loaded from filters
                if (_exactHosts.Contains(host))
                    return true;

                // Domain suffix checks (||domain^ style)
                foreach (var suffix in _domainSuffixes)
                {
                    if (host == suffix || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // Path-based heuristics
                if (path.Contains("/ads/") || path.Contains("/adserver/") || path.Contains("/banner") || path.Contains("/advert"))
                    return true;

                // Query-based heuristics (common ad query params)
                var q = (u.Query ?? string.Empty).ToLowerInvariant();
                if (q.Contains("adurl=") || q.Contains("adid=") || q.Contains("ad_type=") || q.Contains("utm_source=ad"))
                    return true;

                // Regex rules (from filters)
                var full = u.ToString();
                foreach (var rx in _regexRules)
                {
                    try
                    {
                        if (rx.IsMatch(full)) return true;
                    }
                    catch { }
                }
            }
            catch { /* ignore parse errors */ }

            return false;
        }

        private bool IsAllowlistedHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            foreach (var allow in _allowlistHosts)
            {
                if (host.EndsWith(allow, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private string BuildCosmeticCss()
        {
            if (_cosmeticSelectors.Count == 0) return string.Empty;
            var sb = new StringBuilder();
            foreach (var sel in _cosmeticSelectors)
            {
                sb.Append(sel);
                sb.Append(" { display: none !important; visibility: hidden !important; width: 0 !important; height: 0 !important; overflow: hidden !important; } ");
            }
            return sb.ToString();
        }

        private void LoadFiltersFromFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var lines = File.ReadAllLines(path);
                foreach (var raw in lines)
                {
                    var line = raw?.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    if (line.StartsWith("!")) continue; // comment

                    // Cosmetic rule (element hiding) using "##"
                    if (line.Contains("##"))
                    {
                        var parts = line.Split(new[] { "##" }, StringSplitOptions.None);
                        if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                        {
                            var sel = parts[1].Trim();
                            if (!_cosmeticSelectors.Contains(sel))
                                _cosmeticSelectors.Add(sel);
                        }
                        continue;
                    }

                    // Regex rule: /pattern/
                    if (line.StartsWith("/") && line.EndsWith("/"))
                    {
                        try
                        {
                            var pattern = line.Substring(1, line.Length - 2);
                            var rx = new Regex(pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase);
                            _regexRules.Add(rx);
                        }
                        catch { }
                        continue;
                    }

                    // Domain suffix rule: ||example.com^
                    if (line.StartsWith("||"))
                    {
                        var trimmed = line.Substring(2);
                        var idx = trimmed.IndexOf('^');
                        if (idx >= 0) trimmed = trimmed.Substring(0, idx);
                        trimmed = trimmed.Trim().TrimEnd('/');
                        if (!string.IsNullOrEmpty(trimmed) && !_domainSuffixes.Contains(trimmed))
                            _domainSuffixes.Add(trimmed.ToLowerInvariant());
                        continue;
                    }

                    // Otherwise treat as host or URL; extract host if possible
                    var hostCandidate = line;
                    if (hostCandidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        hostCandidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var u = new Uri(hostCandidate);
                            hostCandidate = u.Host;
                        }
                        catch { }
                    }

                    var slash = hostCandidate.IndexOf('/');
                    if (slash >= 0) hostCandidate = hostCandidate.Substring(0, slash);

                    hostCandidate = hostCandidate.Trim();
                    if (!string.IsNullOrEmpty(hostCandidate))
                    {
                        if (!_exactHosts.Contains(hostCandidate))
                            _exactHosts.Add(hostCandidate.ToLowerInvariant());
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LoadFiltersFromFile error: {ex}");
            }
        }

        #endregion

        #region Input handling (shortcuts)


        #endregion
    }

    // Extension helper for CoreWebView2HttpRequestHeaders GetHeader compatibility
    internal static class CoreWebView2HttpRequestHeadersExtensions
    {
        public static string GetHeader(this CoreWebView2HttpRequestHeaders headers, string name)
        {
            try
            {
                // CoreWebView2HttpRequestHeaders exposes GetHeader in newer SDKs; attempt to call it via reflection for compatibility
                var mi = headers.GetType().GetMethod("GetHeader");
                if (mi != null)
                {
                    var val = mi.Invoke(headers, new object[] { name }) as string;
                    return val;
                }

                // Fallback: enumerate headers
                var enumMi = headers.GetType().GetMethod("GetIterator");
                if (enumMi != null)
                {
                    var iter = enumMi.Invoke(headers, null);
                    if (iter != null)
                    {
                        var moveNext = iter.GetType().GetMethod("MoveNext");
                        var currentProp = iter.GetType().GetProperty("Current");
                        while ((bool)moveNext.Invoke(iter, null))
                        {
                            var cur = currentProp.GetValue(iter);
                            var nameProp = cur.GetType().GetProperty("Name");
                            var valueProp = cur.GetType().GetProperty("Value");
                            var n = nameProp.GetValue(cur) as string;
                            var v = valueProp.GetValue(cur) as string;
                            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return v;
                        }
                    }
                }
            }
            catch { }
            return null;
        }
    }
}
