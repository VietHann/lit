namespace LiteLogin.Services;

public sealed record GeoLocaleProfile(string PrimaryLocale, string AcceptLanguage, string FallbackTimezone);

public static class GeoLocaleHelper
{
    private static readonly Dictionary<string, GeoLocaleProfile> CountryMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["KR"] = new("ko-KR", "ko-KR,ko;q=0.9,en-US;q=0.8,en;q=0.7", "Asia/Seoul"),
        ["JP"] = new("ja-JP", "ja-JP,ja;q=0.9,en-US;q=0.8,en;q=0.7", "Asia/Tokyo"),
        ["US"] = new("en-US", "en-US,en;q=0.9", "America/New_York"),
        ["GB"] = new("en-GB", "en-GB,en;q=0.9,en-US;q=0.8", "Europe/London"),
        ["UK"] = new("en-GB", "en-GB,en;q=0.9,en-US;q=0.8", "Europe/London"),
        ["AU"] = new("en-AU", "en-AU,en;q=0.9,en-US;q=0.8", "Australia/Sydney"),
        ["CA"] = new("en-CA", "en-CA,en;q=0.9,en-US;q=0.8", "America/Toronto"),
        ["SG"] = new("en-SG", "en-SG,en;q=0.9,en-US;q=0.8", "Asia/Singapore"),
        ["DE"] = new("de-DE", "de-DE,de;q=0.9,en-US;q=0.8,en;q=0.7", "Europe/Berlin"),
        ["FR"] = new("fr-FR", "fr-FR,fr;q=0.9,en-US;q=0.8,en;q=0.7", "Europe/Paris"),
        ["ES"] = new("es-ES", "es-ES,es;q=0.9,en-US;q=0.8", "Europe/Madrid"),
        ["IT"] = new("it-IT", "it-IT,it;q=0.9,en-US;q=0.8", "Europe/Rome"),
        ["NL"] = new("nl-NL", "nl-NL,nl;q=0.9,en-US;q=0.8", "Europe/Amsterdam"),
        ["BR"] = new("pt-BR", "pt-BR,pt;q=0.9,en-US;q=0.8", "America/Sao_Paulo"),
        ["RU"] = new("ru-RU", "ru-RU,ru;q=0.9,en-US;q=0.8", "Europe/Moscow"),
        ["TW"] = new("zh-TW", "zh-TW,zh;q=0.9,en-US;q=0.8", "Asia/Taipei"),
        ["HK"] = new("zh-HK", "zh-HK,zh;q=0.9,en-US;q=0.8", "Asia/Hong_Kong"),
        ["CN"] = new("zh-CN", "zh-CN,zh;q=0.9,en-US;q=0.8", "Asia/Shanghai"),
        ["TH"] = new("th-TH", "th-TH,th;q=0.9,en-US;q=0.8", "Asia/Bangkok"),
        ["ID"] = new("id-ID", "id-ID,id;q=0.9,en-US;q=0.8", "Asia/Jakarta"),
        ["MY"] = new("ms-MY", "ms-MY,ms;q=0.9,en-US;q=0.8", "Asia/Kuala_Lumpur"),
        ["PH"] = new("en-PH", "en-PH,en;q=0.9,en-US;q=0.8", "Asia/Manila"),
        ["IN"] = new("en-IN", "en-IN,en;q=0.9,en-US;q=0.8", "Asia/Kolkata"),
        ["VN"] = new("vi-VN", "vi-VN,vi;q=0.9,en-US;q=0.8", "Asia/Ho_Chi_Minh")
    };

    private static readonly Dictionary<string, string> CountryNamesVi = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VN"] = "Việt Nam",
        ["JP"] = "Nhật Bản",
        ["KR"] = "Hàn Quốc",
        ["US"] = "Mỹ (USA)",
        ["GB"] = "Anh (UK)",
        ["UK"] = "Anh (UK)",
        ["SG"] = "Singapore",
        ["TW"] = "Đài Loan",
        ["HK"] = "Hồng Kông",
        ["CN"] = "Trung Quốc",
        ["TH"] = "Thái Lan",
        ["ID"] = "Indonesia",
        ["MY"] = "Malaysia",
        ["PH"] = "Philippines",
        ["DE"] = "Đức",
        ["FR"] = "Pháp",
        ["ES"] = "Tây Ban Nha",
        ["IT"] = "Ý",
        ["NL"] = "Hà Lan",
        ["CA"] = "Canada",
        ["AU"] = "Úc",
        ["BR"] = "Brazil",
        ["RU"] = "Nga",
        ["IN"] = "Ấn Độ",
        ["MX"] = "Mexico",
        ["AE"] = "UAE",
        ["KH"] = "Campuchia",
        ["LA"] = "Lào",
        ["MM"] = "Myanmar",
        ["PL"] = "Ba Lan",
        ["SE"] = "Thụy Điển",
        ["CH"] = "Thụy Sĩ",
        ["TR"] = "Thổ Nhĩ Kỳ"
    };

    public static string GetCountryDisplayName(string? countryCode, string? fallbackCountryName = null)
    {
        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            var code = countryCode.Trim().ToUpperInvariant();
            if (CountryNamesVi.TryGetValue(code, out var viName))
                return viName;

            if (!string.IsNullOrWhiteSpace(fallbackCountryName))
                return fallbackCountryName.Trim();

            try
            {
                var region = new System.Globalization.RegionInfo(code);
                if (!string.IsNullOrWhiteSpace(region.EnglishName))
                    return region.EnglishName;
            }
            catch { }

            return code;
        }

        return !string.IsNullOrWhiteSpace(fallbackCountryName) ? fallbackCountryName.Trim() : string.Empty;
    }

    public static GeoLocaleProfile ResolveByCountry(string? countryCode)
    {
        if (!string.IsNullOrWhiteSpace(countryCode) &&
            CountryMap.TryGetValue(countryCode.Trim(), out var found))
        {
            return found;
        }

        // Default to International English so foreign proxies never leak vi-VN
        return new GeoLocaleProfile("en-US", "en-US,en;q=0.9", "UTC");
    }
}
