using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace LivePlayerWin.Services;

public sealed class XtreamCredentials
{
    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string OutputFormat { get; set; } = "ts";
}

public sealed record XtreamCategory(string CategoryId, string CategoryName)
{
    public override string ToString() => CategoryName;
}

public sealed record XtreamChannel(
    string StreamId,
    string Name,
    string CategoryId,
    string StreamIcon)
{
    public override string ToString() => Name;
}

public sealed class XtreamLoadResult
{
    public required List<XtreamCategory> Categories { get; init; }
    public required List<XtreamChannel> Channels { get; init; }
    public string AccountStatus { get; init; } = string.Empty;
    public string ExpirationText { get; init; } = string.Empty;
}

public sealed class XtreamService
{
    public const string AllCategoryId = "__ALL__";

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _configFilePath = Path.Combine(AppContext.BaseDirectory, "xtream_config.json");

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0.20 LibVLC/3.0.20");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    public XtreamCredentials? LoadSavedCredentials()
    {
        try
        {
            if (!File.Exists(_configFilePath))
            {
                return null;
            }

            var json = File.ReadAllText(_configFilePath);
            var creds = JsonSerializer.Deserialize<XtreamCredentials>(json);
            if (creds is null)
            {
                return null;
            }

            creds.OutputFormat = NormalizeFormat(creds.OutputFormat);
            return creds;
        }
        catch
        {
            return null;
        }
    }

    public void SaveCredentials(XtreamCredentials credentials)
    {
        try
        {
            var normalized = new XtreamCredentials
            {
                ServerUrl = NormalizeServerUrl(credentials.ServerUrl),
                Username = credentials.Username.Trim(),
                Password = credentials.Password.Trim(),
                OutputFormat = NormalizeFormat(credentials.OutputFormat)
            };

            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            File.WriteAllText(_configFilePath, json);
        }
        catch
        {
            // تجاهل خطأ الحفظ في حال كان المجلد للقراءة فقط
        }
    }

    public static string NormalizeServerUrl(string rawUrl)
    {
        var url = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }

        return url.TrimEnd('/');
    }

    public static string NormalizeFormat(string? format)
    {
        return string.Equals(format?.Trim(), "m3u8", StringComparison.OrdinalIgnoreCase)
            ? "m3u8"
            : "ts";
    }

    public static string BuildLiveStreamUrl(XtreamCredentials credentials, string streamId)
    {
        var baseUrl = NormalizeServerUrl(credentials.ServerUrl);
        var user = Uri.EscapeDataString(credentials.Username.Trim());
        var pass = Uri.EscapeDataString(credentials.Password.Trim());
        var ext = NormalizeFormat(credentials.OutputFormat);
        return $"{baseUrl}/live/{user}/{pass}/{streamId}.{ext}";
    }

    public async Task<XtreamLoadResult> LoadLiveChannelsAsync(
        XtreamCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = NormalizeServerUrl(credentials.ServerUrl);
        var username = credentials.Username.Trim();
        var password = credentials.Password.Trim();

        if (string.IsNullOrWhiteSpace(baseUrl) ||
            string.IsNullOrWhiteSpace(username) ||
            string.IsNullOrWhiteSpace(password))
        {
            throw new ArgumentException("أدخل رابط السيرفر واسم المستخدم وكلمة المرور.");
        }

        var authQuery = $"username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}";

        // 1) التحقق من صحة الحساب وحالة الاشتراك
        string accountStatus;
        string expirationText;
        using (var authDoc = await FetchJsonAsync($"{baseUrl}/player_api.php?{authQuery}", cancellationToken))
        {
            if (authDoc.RootElement.ValueKind != JsonValueKind.Object ||
                !authDoc.RootElement.TryGetProperty("user_info", out var userInfo) ||
                userInfo.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("استجابة غير متوقعة من السيرفر — تأكد من رابط Xtream الصحيح.");
            }

            var authVal = GetJsonString(userInfo, "auth");
            if (authVal != "1" && !string.Equals(authVal, "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("فشل تسجيل الدخول: تأكد من اسم المستخدم أو كلمة المرور.");
            }

            accountStatus = GetJsonString(userInfo, "status");
            expirationText = FormatExpiration(GetJsonString(userInfo, "exp_date"));
        }

        // 2) جلب مجموعات القنوات المباشرة فقط
        var categories = new List<XtreamCategory>();
        try
        {
            using var catDoc = await FetchJsonAsync(
                $"{baseUrl}/player_api.php?{authQuery}&action=get_live_categories",
                cancellationToken);

            if (catDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in catDoc.RootElement.EnumerateArray())
                {
                    var id = GetJsonString(item, "category_id");
                    var name = GetJsonString(item, "category_name");
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                    {
                        categories.Add(new XtreamCategory(id, name));
                    }
                }
            }
        }
        catch
        {
            // نواصل جلب القنوات حتى لو لم يُرجع السيرفر تصنيفات
        }

        // 3) جلب القنوات المباشرة فقط (بدون أفلام أو مسلسلات)
        var channels = new List<XtreamChannel>(4096);
        using (var streamsDoc = await FetchJsonAsync(
            $"{baseUrl}/player_api.php?{authQuery}&action=get_live_streams",
            cancellationToken))
        {
            if (streamsDoc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("لم يُرجع السيرفر قائمة قنوات مباشرة صالحة.");
            }

            foreach (var item in streamsDoc.RootElement.EnumerateArray())
            {
                var streamId = GetJsonString(item, "stream_id");
                var name = GetJsonString(item, "name");
                if (string.IsNullOrEmpty(streamId) || string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var categoryId = GetJsonString(item, "category_id");
                var icon = GetJsonString(item, "stream_icon");
                channels.Add(new XtreamChannel(streamId, name, categoryId, icon));
            }
        }

        categories.Insert(0, new XtreamCategory(AllCategoryId, $"الكل ({channels.Count:N0})"));

        return new XtreamLoadResult
        {
            Categories = categories,
            Channels = channels,
            AccountStatus = accountStatus,
            ExpirationText = expirationText
        };
    }

    private static async Task<JsonDocument> FetchJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"رفض السيرفر الاتصال (HTTP {(int)response.StatusCode}).");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static string GetJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return string.Empty;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty
        };
    }

    private static string FormatExpiration(string rawExpDate)
    {
        if (string.IsNullOrWhiteSpace(rawExpDate) ||
            string.Equals(rawExpDate, "null", StringComparison.OrdinalIgnoreCase))
        {
            return "غير محدد";
        }

        if (long.TryParse(rawExpDate, out var unixSeconds) && unixSeconds > 0)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds)
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd");
            }
            catch
            {
                return rawExpDate;
            }
        }

        return rawExpDate;
    }
}
