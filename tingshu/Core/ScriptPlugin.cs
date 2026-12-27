using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using Jint;
using Jint.Native;
using Jint.Native.Function;
using TingShu.Sdk;

namespace tingshu.Core;

internal sealed class ScriptPlugin
{
    private readonly Engine _engine;
    private readonly List<JsValue> _sources = new();

    public string Name { get; }
    public string? Version { get; }
    public string? Author { get; }
    public IReadOnlyList<JsValue> Sources => _sources;

    public ScriptPlugin(string directory)
    {
        var manifestPath = Path.Combine(directory, "manifest.json");
        ScriptManifest manifest;
        if (File.Exists(manifestPath))
        {
            manifest = JsonSerializer.Deserialize<ScriptManifest>(File.ReadAllText(manifestPath), JsonStore.Options)
                ?? throw new InvalidDataException("manifest.json 内容无效");
        }
        else
        {
            manifest = new ScriptManifest
            {
                Scripts = Directory.GetFiles(directory, "*.js", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList()!
            };
        }

        Name = string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileName(directory) : manifest.Name;
        Version = manifest.Version;
        Author = manifest.Author;
        if (manifest.Scripts == null || manifest.Scripts.Count == 0) throw new InvalidDataException("插件包里没有 JavaScript 脚本");

        _engine = new Engine(options => options
            .TimeoutInterval(TimeSpan.FromMinutes(2))
            .MaxStatements(2_000_000)
            .LimitRecursion(128));
        RegisterGlobals();
        _engine.SetValue("registerSource", new Func<JsValue, JsValue>(RegisterSource));

        foreach (var script in manifest.Scripts)
        {
            if (string.IsNullOrWhiteSpace(script)) continue;
            var path = Path.GetFullPath(Path.Combine(directory,
                script.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"脚本路径无效：{script}");
            if (!File.Exists(path)) throw new FileNotFoundException($"插件脚本不存在：{script}", path);
            _engine.Execute(File.ReadAllText(path), script);
        }

        if (_sources.Count == 0) throw new InvalidDataException("插件脚本没有调用 registerSource 注册书源");
    }

    public object? Invoke(JsValue source, string method, params object?[] args)
    {
        lock (_engine)
        {
            var sourceObject = source.AsObject();
            var function = sourceObject.Get(method);
            if (!IsFunction(function)) return null;
            var callArgs = args.Select(ToJsValue).ToArray();
            var result = _engine.Invoke(function, source, callArgs);
            return result.IsUndefined() || result.IsNull() ? null : FromJsValue(result);
        }
    }

    public void InitializeSource(JsValue source, ISourceHost host)
    {
        lock (_engine)
            source.AsObject().Set("host", JsValue.FromObject(_engine, new ScriptHost(host, this)));
    }

    public object? GetProperty(JsValue source, string property)
    {
        lock (_engine)
        {
            var value = source.AsObject().Get(property);
            return value.IsUndefined() || value.IsNull() ? null : FromJsValue(value);
        }
    }

    public string GetString(JsValue source, string property, string fallback = "")
    {
        lock (_engine)
        {
            var value = source.AsObject().Get(property);
            return value.IsUndefined() || value.IsNull() ? fallback : value.ToString();
        }
    }

    public bool GetBool(JsValue source, string property, bool fallback = false)
    {
        lock (_engine)
        {
            var value = source.AsObject().Get(property);
            if (value.IsUndefined() || value.IsNull()) return fallback;
            if (value.IsBoolean()) return value.AsBoolean();
            if (value.IsNumber()) return value.AsNumber() != 0;
            return !value.IsString() || value.AsString().Length > 0;
        }
    }

    public int GetInt(JsValue source, string property, int fallback = 0)
    {
        lock (_engine)
        {
            var value = source.AsObject().Get(property);
            return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result : fallback;
        }
    }

    public bool HasFunction(JsValue source, string property)
    {
        lock (_engine) return source.AsObject().Get(property).IsObject() && source.AsObject().Get(property).AsObject() is Function;
    }

    public object? InvokeCallback(JsValue callback, params object?[] args)
    {
        // WebView callbacks run on the UI thread while the script thread waits for them.
        var result = _engine.Invoke(callback, JsValue.Undefined, args.Select(ToJsValue).ToArray());
        return result.IsUndefined() || result.IsNull() ? null : FromJsValue(result);
    }

    public void ThrowScriptException(Exception exception)
    {
        var error = _engine.Intrinsics.Error.Construct(exception.Message);
        var status = exception is HttpRequestException { StatusCode: { } code } ? (int)code : 0;
        error.CreateDataProperty(JsValue.FromObject(_engine, "status"), JsValue.FromObject(_engine, status));
        error.CreateDataProperty(JsValue.FromObject(_engine, "cancelled"),
            JsValue.FromObject(_engine, exception is OperationCanceledException));
        throw new Jint.Runtime.JavaScriptException(error);
    }

    public string Serialize(JsValue value)
    {
        return JsonSerializer.Serialize(value.ToObject());
    }

    private JsValue RegisterSource(JsValue source)
    {
        if (!source.IsObject()) throw new InvalidDataException("registerSource 参数必须是对象");
        _sources.Add(source);
        return source;
    }

    private void RegisterGlobals()
    {
        _engine.SetValue("at", new Func<JsValue, string, JsValue>(GetAt));
        _engine.SetValue("__str", new Func<JsValue, JsValue, string>(GetStringValue));
        _engine.SetValue("__int", new Func<JsValue, JsValue, JsValue, int>(GetIntValue));
        _engine.SetValue("__items", new Func<JsValue, JsValue, JsValue[]>(GetItems));
        _engine.SetValue("__regexInt", new Func<JsValue, JsValue, JsValue, int>(RegexInt));
        _engine.SetValue("parseJson", new Func<string, JsValue>(ParseJson));
        _engine.SetValue("md5", new Func<string, string>(value => Hash(value, MD5.Create())));
        _engine.SetValue("sha256", new Func<string, string>(value => Hash(value, SHA256.Create())));
        _engine.Execute("""
            function str(value, path) { return __str(value, path); }
            function int(value, path, fallback) { return __int(value, path, fallback); }
            function items(value, path) { return __items(value, path); }
            function regexInt(value, pattern, fallback) { return __regexInt(value, pattern, fallback); }
            """);
    }

    private JsValue GetAt(JsValue value, string path)
    {
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (value.IsNull() || value.IsUndefined()) return JsValue.Null;
            var obj = value.AsObject();
            value = int.TryParse(part, out var index) ? obj.Get(index) : obj.Get(part);
        }
        return value;
    }

    private string GetStringValue(JsValue value, JsValue path)
    {
        if (!path.IsUndefined() && !path.IsNull()) value = GetAt(value, path.ToString());
        return value.IsNull() || value.IsUndefined() ? "" : value.ToString();
    }

    private int GetIntValue(JsValue value, JsValue path, JsValue fallback)
    {
        if (!path.IsUndefined() && !path.IsNull()) value = GetAt(value, path.ToString());
        var defaultValue = int.TryParse(fallback.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDefault)
            ? parsedDefault : 0;
        return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;
    }

    private JsValue[] GetItems(JsValue value, JsValue path)
    {
        if (!path.IsUndefined() && !path.IsNull()) value = GetAt(value, path.ToString());
        if (!value.IsArray()) return Array.Empty<JsValue>();
        var array = value.AsArray();
        return Enumerable.Range(0, (int)array.Length)
            .Select(index => array.Get(index))
            .ToArray();
    }

    private int RegexInt(JsValue text, JsValue pattern, JsValue fallback)
    {
        var defaultValue = int.TryParse(fallback.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDefault)
            ? parsedDefault : 0;
        var expression = pattern.ToString();
        if (expression.StartsWith('/') && expression.LastIndexOf('/') > 0)
            expression = expression[1..expression.LastIndexOf('/')];
        var match = System.Text.RegularExpressions.Regex.Match(text.ToString(), expression);
        return match.Success && int.TryParse(match.Groups.Count > 1 ? match.Groups[1].Value : match.Value, out var value)
            ? value : defaultValue;
    }

    private JsValue ParseJson(string text)
    {
        text = text.Trim();
        if (text.Length > 0 && text[0] != '{' && text[0] != '[')
        {
            var start = text.IndexOfAny(['{', '[']);
            var end = text.LastIndexOfAny(['}', ']']);
            if (start >= 0 && end > start) text = text[start..(end + 1)];
        }
        using var document = JsonDocument.Parse(text);
        return FromJsonElement(document.RootElement);
    }

    public JsValue ParseJsonValue(string text)
    {
        lock (_engine) return ParseJson(text);
    }

    private JsValue ToJsValue(object? value)
    {
        if (value == null) return JsValue.Null;
        if (value is string or bool or byte or short or int or long or float or double or decimal)
            return JsValue.FromObject(_engine, value);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value, JsonStore.Options));
        return FromJsonElement(document.RootElement);
    }

    private JsValue FromJsonElement(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return JsValue.Null;
            case JsonValueKind.True:
                return JsValue.FromObject(_engine, true);
            case JsonValueKind.False:
                return JsValue.FromObject(_engine, false);
            case JsonValueKind.String:
                return JsValue.FromObject(_engine, value.GetString());
            case JsonValueKind.Number:
                return JsValue.FromObject(_engine, value.GetDouble());
            case JsonValueKind.Array:
            {
                var array = _engine.Intrinsics.Array.Construct([]);
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    array.Set(JsValue.FromObject(_engine, index++), FromJsonElement(item), array);
                return array;
            }
            case JsonValueKind.Object:
            {
                var obj = _engine.Intrinsics.Object.Construct([]);
                foreach (var property in value.EnumerateObject())
                    obj.CreateDataProperty(JsValue.FromObject(_engine, property.Name), FromJsonElement(property.Value));
                return obj;
            }
            default:
                return JsValue.Undefined;
        }
    }

    private static bool IsFunction(JsValue value) => value.IsObject() && value.AsObject() is Function;

    private object? FromJsValue(JsValue value)
    {
        if (value.IsString()) return value.AsString();
        if (value.IsBoolean()) return value.AsBoolean();
        if (value.IsNumber()) return value.AsNumber();
        return JsonSerializer.Deserialize<JsonElement>(Serialize(value));
    }

    private static string Hash(string value, HashAlgorithm algorithm)
    {
        using (algorithm) return Convert.ToHexString(algorithm.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private sealed class ScriptManifest
    {
        public string Name { get; set; } = "";
        public string? Version { get; set; }
        public string? Author { get; set; }
        public List<string> Scripts { get; set; } = new();
    }
}

internal class ScriptSource : SourceBase, IConfigurableSource, ILoginSource, IAudioHeaders, ICoverHeaders, IIncrementalEpisodes, IPlaybackStateListener
{
    protected readonly ScriptPlugin Plugin;
    protected readonly JsValue Source;
    private readonly ConcurrentDictionary<string, IDictionary<string, string>> _audioHeaders = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<ConfigItem> _config;

    public ScriptSource(ScriptPlugin plugin, JsValue source)
    {
        Plugin = plugin;
        Source = source;
        Id = plugin.GetString(source, "id");
        Name = plugin.GetString(source, "name");
        Url = plugin.GetString(source, "url");
        Description = plugin.GetString(source, "description");
        Group = plugin.GetString(source, "group", "听书");
        EnabledByDefault = plugin.GetBool(source, "enabledByDefault", true);
        IsMultipleEpisodePages = plugin.GetBool(source, "multipleEpisodePages");
        IsSearchable = plugin.HasFunction(source, "search");
        IsDiscoverable = plugin.HasFunction(source, "categoryMenus") && plugin.HasFunction(source, "categoryPage");
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("书源必须设置 id 和 name");
        _config = ReadConfig();
    }

    public override string Id { get; }
    public override string Name { get; }
    public override string Url { get; }
    public override string Description { get; }
    public override string Group { get; }
    public override bool IsSearchable { get; }
    public override bool IsDiscoverable { get; }
    public override bool IsMultipleEpisodePages { get; }
    public override bool EnabledByDefault { get; }
    public string LoginUrl => Plugin.GetString(Source, "loginUrl");
    public bool LoginDesktop => Plugin.GetBool(Source, "loginDesktop", true);

    public override void Initialize(ISourceHost host)
    {
        base.Initialize(host);
        Plugin.InitializeSource(Source, host);
    }

    public override Task<SearchResult> SearchAsync(string keywords, int page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = Plugin.Invoke(Source, "search", keywords, page);
        return Task.FromResult(ConvertResult<SearchResult>(value, "search"));
    }

    public override Task<IReadOnlyList<CategoryMenu>> GetCategoryMenusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = Plugin.Invoke(Source, "categoryMenus");
        IReadOnlyList<CategoryMenu> menus = ConvertResult<List<CategoryMenu>>(value, "categoryMenus").AsReadOnly();
        return Task.FromResult(menus);
    }

    public override Task<CategoryPage> GetCategoryPageAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = Plugin.Invoke(Source, "categoryPage", url);
        return Task.FromResult(ConvertResult<CategoryPage>(value, "categoryPage"));
    }

    public override Task<BookDetail> GetBookDetailAsync(string bookUrl, bool loadEpisodes, bool loadFullPages, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var value = Plugin.Invoke(Source, "bookDetail", bookUrl, loadEpisodes, loadFullPages);
        return Task.FromResult(ConvertResult<BookDetail>(value, "bookDetail"));
    }

    public override AudioExtractor GetAudioExtractor()
    {
        if (!Plugin.HasFunction(Source, "audio")) return AudioExtractor.Direct;
        return AudioExtractor.Custom((url, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var value = Plugin.Invoke(Source, "audio", url);
            if (value is string audioUrl) return Task.FromResult(audioUrl);
            if (value is JsonElement json && json.ValueKind == JsonValueKind.Object)
            {
                var resolved = json.TryGetProperty("url", out var urlValue) ? urlValue.GetString() : null;
                if (string.IsNullOrWhiteSpace(resolved)) throw new InvalidDataException("audio() 没有返回有效的 url");
                if (json.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
                    _audioHeaders[resolved] = headers.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);
                return Task.FromResult(resolved);
            }
            throw new InvalidDataException("audio() 必须返回地址字符串或 { url, headers }");
        });
    }

    public IDictionary<string, string>? GetAudioHeaders(string audioUrl)
    {
        var headers = _audioHeaders.TryGetValue(audioUrl, out var saved)
            ? new Dictionary<string, string>(saved, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Plugin.HasFunction(Source, "audioHeaders") &&
            Plugin.Invoke(Source, "audioHeaders", audioUrl) is JsonElement json &&
            json.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in json.EnumerateObject()) headers[header.Name] = header.Value.ToString();
        }
        return headers.Count > 0 ? headers : null;
    }

    public bool TryGetCoverHeaders(string coverUrl, IDictionary<string, string> headers)
    {
        if (!Plugin.HasFunction(Source, "coverHeaders") ||
            Plugin.Invoke(Source, "coverHeaders", coverUrl) is not JsonElement json ||
            json.ValueKind != JsonValueKind.Object) return false;
        foreach (var header in json.EnumerateObject()) headers[header.Name] = header.Value.ToString();
        return headers.Count > 0;
    }

    public IReadOnlyList<ConfigItem> GetConfigItems() => _config;

    public Task<BookDetail?> UpdateEpisodesAsync(string bookUrl, IReadOnlyList<Episode> known, CancellationToken ct)
    {
        if (!Plugin.HasFunction(Source, "updateEpisodes")) return Task.FromResult<BookDetail?>(null);
        ct.ThrowIfCancellationRequested();
        var serializedEpisodes = known.Select(e => new { title = e.Title, url = e.Url, isFree = e.IsFree, coverUrl = e.CoverUrl }).ToList();
        var result = Plugin.Invoke(Source, "updateEpisodes", bookUrl, serializedEpisodes);
        return Task.FromResult(result == null ? null : ConvertResult<BookDetail>(result, "updateEpisodes"));
    }

    public void OnPlaybackStateChanged(string state)
    {
        if (Plugin.HasFunction(Source, "onPlaybackState")) Plugin.Invoke(Source, "onPlaybackState", state);
    }

    private IReadOnlyList<ConfigItem> ReadConfig()
    {
        var value = Plugin.GetProperty(Source, "config");
        if (value is not JsonElement json || json.ValueKind != JsonValueKind.Array) return Array.Empty<ConfigItem>();
        var result = new List<ConfigItem>();
        foreach (var item in json.EnumerateArray())
        {
            var key = item.TryGetProperty("key", out var keyValue) ? keyValue.GetString() ?? "" : "";
            var label = item.TryGetProperty("label", out var labelValue) ? labelValue.GetString() ?? key : key;
            var type = item.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : "text";
            var defaultValue = item.TryGetProperty("default", out var defaultNode) ? defaultNode.ToString() : "";
            if (type == "switch")
                result.Add(new ConfigItem.Switch(key, label, bool.TryParse(defaultValue, out var enabled) && enabled));
            else if (type == "select")
            {
                var options = item.TryGetProperty("options", out var optionNode) && optionNode.ValueKind == JsonValueKind.Array
                    ? optionNode.EnumerateArray().Select(o => o.ToString()).ToArray() : Array.Empty<string>();
                result.Add(new ConfigItem.Select(key, label, options, defaultValue));
            }
            else if (type == "button") { }
            else result.Add(new ConfigItem.Text(key, label, defaultValue));
        }
        return result;
    }

    private T ConvertResult<T>(object? result, string method)
    {
        if (result is not JsonElement json || json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new InvalidDataException($"{method}() 没有返回有效结果");
        return JsonSerializer.Deserialize<T>(json.GetRawText(), JsonStore.Options)
            ?? throw new InvalidDataException($"{method}() 返回的数据格式无效");
    }

}

internal sealed class VerifiedScriptSource(ScriptPlugin plugin, JsValue source)
    : ScriptSource(plugin, source), ISearchVerification
{
    public string GetSearchVerificationUrl(string keywords)
        => Plugin.Invoke(Source, "searchVerificationUrl", keywords) as string
            ?? throw new InvalidDataException("searchVerificationUrl() 没有返回有效网址");

    public bool SearchVerificationDesktop => Plugin.GetBool(Source, "searchVerificationDesktop", true);
    public int SearchDelaySeconds => Plugin.GetInt(Source, "searchDelaySeconds");

    public bool IsVerificationPassed(string pageTitle)
        => Plugin.HasFunction(Source, "isVerificationPassed")
            ? Plugin.Invoke(Source, "isVerificationPassed", pageTitle) is true
            : !string.IsNullOrEmpty(pageTitle) && !pageTitle.Contains("验证");
}

internal sealed class ScriptHost
{
    private readonly ISourceHost _host;
    private readonly ScriptPlugin _plugin;

    public ScriptHost(ISourceHost host, ScriptPlugin plugin)
    {
        _host = host;
        _plugin = plugin;
    }

    public bool playsAnyDownload => true;
    public string getString(string url, JsValue? options = null)
        => RunHost(() => _host.GetStringAsync(url, ReadOptions(Normalize(options))).GetAwaiter().GetResult());
    public JsValue getJson(string url, JsValue? options = null) => _plugin.ParseJsonValue(getString(url, options));
    public ScriptDocument getHtml(string url, JsValue? options = null)
        => RunHost(() => new ScriptDocument(_host.GetHtmlAsync(url, ReadOptions(Normalize(options))).GetAwaiter().GetResult()));
    public ScriptDocument parseHtml(string html, string? baseUrl = null) => new(_host.ParseHtml(html, baseUrl));
    public string htmlDecode(string text) => System.Net.WebUtility.HtmlDecode(text);
    public string getPref(string key, string? defaultValue = null) => _host.GetPref(key, defaultValue) ?? defaultValue ?? "";
    public void setPref(string key, string? value) => _host.SetPref(key, value);
    public void toast(string message) => _host.Toast(message);
    public void log(string message) => _host.Log(message);
    public void progress(string? message) => _host.ReportProgress(message);
    public void sleep(int milliseconds) => Thread.Sleep(Math.Clamp(milliseconds, 0, 60_000));
    public string userAgent(bool desktop = false) => desktop ? _host.DesktopUserAgent : _host.MobileUserAgent;
    public string webViewUA() => WebViewService.Instance.GetUserAgentAsync().GetAwaiter().GetResult();
    public string uuid() => Guid.NewGuid().ToString("N");
    public string md5(string text) => Hash(text, MD5.Create());
    public string sha256(string text) => Hash(text, SHA256.Create());
    public string base64Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    public string base64Decode(string text)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
        catch (FormatException) { return ""; }
    }
    public string aesEcbDecrypt(string data, string keyHex)
    {
        var bytes = Convert.FromBase64String(data);
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = Convert.FromHexString(keyHex);
        using var transform = aes.CreateDecryptor();
        return Encoding.UTF8.GetString(transform.TransformFinalBlock(bytes, 0, bytes.Length));
    }
    public long cacheAge(string name)
    {
        var path = CachePath(name);
        return File.Exists(path) ? (long)(DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMilliseconds : -1;
    }
    public string readCache(string name)
    {
        var path = CachePath(name);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }
    public void writeCache(string name, string text)
    {
        var path = CachePath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
    public string finalUrl(string url, JsValue? options = null)
        => RunHost(() =>
        {
            using var response = HttpService.SendAsync(url, ReadOptions(Normalize(options)), CancellationToken.None).GetAwaiter().GetResult();
            return response.RequestMessage?.RequestUri?.ToString() ?? url;
        });
    public int status(string url, JsValue? options = null)
        => RunHost(() =>
        {
            using var response = HttpService.SendAsync(url, ReadOptions(Normalize(options)), CancellationToken.None, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            return (int)response.StatusCode;
        });
    public object fetch(string url, JsValue? options = null)
        => RunHost(() =>
        {
            using var response = HttpService.SendAsync(url, ReadOptions(Normalize(options)), CancellationToken.None).GetAwaiter().GetResult();
            var body = HttpService.Decode(response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(),
                ReadOptions(Normalize(options)).Encoding ?? response.Content.Headers.ContentType?.CharSet);
            return new { status = (int)response.StatusCode, body };
        });
    public string cookies(string url)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            foreach (System.Net.Cookie cookie in HttpService.Cookies.GetCookies(uri))
                values[cookie.Name] = cookie.Value;
        }
        var webView = WebViewService.Instance.GetCookiesAsync(url).GetAwaiter().GetResult();
        foreach (var pair in webView.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator > 0) values[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
        }
        return string.Join("; ", values.Select(pair => $"{pair.Key}={pair.Value}"));
    }
    public string getCacheDir(string subDir = "") => _host.GetCacheDir(subDir);
    public string render(string url, JsValue? options = null)
    {
        options = Normalize(options);
        var desktop = GetOptionBool(options, "desktop");
        var script = GetOptionString(options, "script");
        var timeout = GetOptionInt(options, "timeout", 25_000);
        var nativeUA = GetOptionBool(options, "nativeUA");
        var parseFunction = GetFunction(options, "parse");
        Func<string, string?>? parse = IsFunction(parseFunction)
            ? html => _plugin.InvokeCallback(parseFunction, html)?.ToString()
            : null;
        return RunHost(() => WebViewService.Instance.RenderAsync(url, desktop, script, parse, TimeSpan.FromMilliseconds(timeout), CancellationToken.None, nativeUA)
            .GetAwaiter().GetResult());
    }
    public string sniff(string url, JsValue? options = null)
    {
        options = Normalize(options);
        var desktop = GetOptionBool(options, "desktop");
        var timeout = GetOptionInt(options, "timeout", 25_000);
        var script = GetOptionString(options, "script");
        var nativeUA = GetOptionBool(options, "nativeUA");
        var validateFunction = GetFunction(options, "validate");
        Func<string, bool>? validate = IsFunction(validateFunction)
            ? candidate => _plugin.InvokeCallback(validateFunction, candidate) is true
            : null;
        return RunHost(() => WebViewService.Instance.SniffAsync(url, desktop, validate, TimeSpan.FromMilliseconds(timeout), CancellationToken.None, script, nativeUA)
            .GetAwaiter().GetResult());
    }
    public JsValue getStrings(JsValue urls, JsValue? options = null, int concurrency = 4)
    {
        var normalizedOptions = Normalize(options);
        var list = ReadJson(urls).EnumerateArray().Select(u => u.GetString() ?? "").ToArray();
        var common = ReadOptions(normalizedOptions);
        var optionsByUrl = ReadJson(normalizedOptions);
        using var semaphore = new SemaphoreSlim(Math.Clamp(concurrency, 1, 16));
        var tasks = list.Select((url, index) => Task.Run(async () =>
        {
            var requestOptions = optionsByUrl.ValueKind == JsonValueKind.Array && index < optionsByUrl.GetArrayLength()
                ? FromJson(optionsByUrl[index]) : common;
            await semaphore.WaitAsync();
            try { return await HttpService.GetStringAsync(url, requestOptions, CancellationToken.None); }
            catch { return null; }
            finally { semaphore.Release(); }
        })).ToArray();
        var result = Task.WhenAll(tasks).GetAwaiter().GetResult();
        return _plugin.ParseJsonValue(JsonSerializer.Serialize(result));
    }

    private JsonElement ReadJson(JsValue value)
    {
        if (value.IsUndefined() || value.IsNull()) return JsonDocument.Parse("null").RootElement.Clone();
        var text = _plugin.Serialize(value);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private T RunHost<T>(Func<T> action)
    {
        try { return action(); }
        catch (Jint.Runtime.JavaScriptException) { throw; }
        catch (Exception ex) { _plugin.ThrowScriptException(ex); throw; }
    }

    private RequestOptions ReadOptions(JsValue value)
    {
        if (value.IsUndefined() || value.IsNull()) return new RequestOptions();
        if (!value.IsObject()) return new RequestOptions();
        var json = ReadJson(value);
        if (json.ValueKind != JsonValueKind.Object) return new RequestOptions();
        var options = new RequestOptions
        {
            Desktop = GetBool(json, "desktop"),
            Method = GetString(json, "method", "GET"),
            Body = GetString(json, "body"),
            ContentType = GetString(json, "contentType"),
            Encoding = GetString(json, "encoding"),
            UseWebViewCookies = GetBool(json, "useWebViewCookies"),
        };
        if (json.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
            options.Headers = headers.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        return options;
    }

    private string CachePath(string name)
    {
        var root = Path.GetFullPath(_host.GetCacheDir());
        var path = Path.GetFullPath(Path.Combine(root, name));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("缓存名称无效");
        return path;
    }

    private static bool GetBool(JsonElement json, string name, bool fallback = false)
        => json.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.True : fallback;
    private static int GetInt(JsonElement json, string name, int fallback)
        => json.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : fallback;
    private static string GetString(JsonElement json, string name, string fallback = "")
        => json.TryGetProperty(name, out var value) ? value.ToString() : fallback;
    private static JsValue GetFunction(JsValue options, string name)
        => options.IsObject() ? options.AsObject().Get(name) : JsValue.Undefined;
    private static JsValue Normalize(JsValue? value) => value ?? JsValue.Undefined;
    private static bool IsFunction(JsValue value) => value.IsObject() && value.AsObject() is Function;
    private static bool GetOptionBool(JsValue options, string name)
    {
        if (!options.IsObject()) return false;
        var value = options.AsObject().Get(name);
        return value.IsBoolean() && value.AsBoolean();
    }
    private static int GetOptionInt(JsValue options, string name, int fallback)
    {
        if (!options.IsObject()) return fallback;
        var value = options.AsObject().Get(name);
        return value.IsNumber() && int.TryParse(value.ToString(), out var number) ? number : fallback;
    }
    private static string GetOptionString(JsValue options, string name)
    {
        if (!options.IsObject()) return "";
        var value = options.AsObject().Get(name);
        return value.IsUndefined() || value.IsNull() ? "" : value.ToString();
    }
    private static RequestOptions FromJson(JsonElement json)
    {
        var options = new RequestOptions
        {
            Desktop = GetBool(json, "desktop"),
            Method = GetString(json, "method", "GET"),
            Body = GetString(json, "body"),
            ContentType = GetString(json, "contentType"),
            Encoding = GetString(json, "encoding"),
            UseWebViewCookies = GetBool(json, "useWebViewCookies"),
        };
        if (json.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
            options.Headers = headers.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        return options;
    }
    private static string Hash(string text, HashAlgorithm algorithm)
    {
        using (algorithm) return Convert.ToHexString(algorithm.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}

internal sealed class ScriptDocument(IDocument document)
{
    private readonly ScriptElement _element = new(document, null, true);
    public ScriptElement first(string selector) => _element.first(selector);
    public ScriptElement[] select(string selector) => _element.select(selector);
    public ScriptElement byId(string id) => _element.byId(id);
}

internal sealed class ScriptElement
{
    private readonly IParentNode? _parent;
    private readonly IElement? _element;
    private readonly bool _isRoot;
    private static readonly ScriptElement Empty = new(null, null);

    public ScriptElement(IParentNode? parent, IElement? element, bool isRoot = false)
    {
        _parent = parent;
        _element = element;
        _isRoot = isRoot;
    }

    public bool exists() => _element != null;
    public string text() => _element?.Text() ?? "";
    public string ownText() => _element?.OwnText() ?? "";
    public string attr(string name) => _element.Attr(name);
    public string absUrl(string name) => _element.AbsUrl(name);
    public string html() => _element?.InnerHtml ?? "";
    public string outerHtml() => _element?.OuterHtml ?? "";
    public string tag() => _element?.TagName.ToLowerInvariant() ?? "";
    public bool hasClass(string name) => _element?.ClassList.Contains(name) ?? false;
    public ScriptElement first(string selector)
    {
        if (_element == null && !_isRoot) return Empty;
        var parent = _element ?? _parent;
        return parent?.QuerySelector(selector) is { } element ? new ScriptElement(element, element) : Empty;
    }
    public ScriptElement[] select(string selector)
    {
        if (_element == null && !_isRoot) return Array.Empty<ScriptElement>();
        return (_element ?? _parent)?.QuerySelectorAll(selector).Select(e => new ScriptElement(e, e)).ToArray() ?? Array.Empty<ScriptElement>();
    }
    public ScriptElement[] children() => _element?.Children.Select(e => new ScriptElement(e, e)).ToArray() ?? Array.Empty<ScriptElement>();
    public ScriptElement parent() => _element?.ParentElement is { } parent ? new ScriptElement(parent, parent) : Empty;
    public ScriptElement byId(string id)
    {
        if (_element == null && !_isRoot) return Empty;
        var element = (_element ?? _parent)?.QuerySelector("#" + System.Text.RegularExpressions.Regex.Replace(id, "([^a-zA-Z0-9_-])", "\\\\$1"));
        return element == null ? Empty : new ScriptElement(element, element);
    }
}
