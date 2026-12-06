using System.Globalization;

namespace WTReplay.Desktop;

internal static class ReplayMapCatalog
{
    private static readonly Dictionary<string, string> MapNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["air_africa_desert"] = "突尼斯（空战）",
        ["air_falklands"] = "福克兰群岛（空战）",
        ["air_ladoga"] = "拉多加湖（空战）",
        ["air_smolensk"] = "斯摩棱斯克（空战）",
        ["air_vietnam"] = "越南（空战）",
        ["arcade_asia_4roads"] = "亚洲山谷（街机）",
        ["arcade_norway_green"] = "挪威峡湾（夏）",
        ["arcade_norway_plain"] = "挪威峡湾（平原）",
        ["arcade_rice_terraces"] = "梯田",
        ["avg_abandoned_factory"] = "废弃工厂",
        ["avg_abandoned_town"] = "废弃小镇",
        ["avg_africa_desert"] = "突尼斯",
        ["avg_alaska_town"] = "阿拉斯加",
        ["avg_american_valley"] = "美国沙漠",
        ["avg_aral_sea"] = "咸海",
        ["avg_arctic"] = "北极",
        ["avg_ardennes"] = "阿登",
        ["avg_ardennes_snow"] = "阿登（冬）",
        ["avg_berlin"] = "柏林",
        ["avg_breslau"] = "布雷斯劳",
        ["avg_container_port"] = "集装箱港口",
        ["avg_eastern_europe"] = "东欧",
        ["avg_egypt_sinai"] = "西奈沙丘",
        ["avg_european_fortress"] = "白石要塞",
        ["avg_falklands"] = "达尔文山",
        ["avg_finland"] = "芬兰",
        ["avg_fulda"] = "富尔达缺口",
        ["avg_greece"] = "阿提卡",
        ["avg_hurtgen"] = "许特根森林",
        ["avg_iberian_castle"] = "伊比利亚城堡",
        ["avg_ireland"] = "灰烬之河",
        ["avg_israel"] = "太阳城",
        ["avg_japan"] = "日本",
        ["avg_karelia_forest_a"] = "卡累利阿",
        ["avg_karpaty_passage"] = "喀尔巴阡山脉",
        ["avg_lazzaro_italy_new_city"] = "坎帕尼亚",
        ["avg_maginot_rework"] = "马奇诺防线",
        ["avg_mozdok"] = "莫兹多克",
        ["avg_netherlands"] = "北荷兰",
        ["avg_normandy"] = "诺曼底",
        ["avg_northern_india"] = "普拉德什",
        ["avg_northern_valley"] = "黄金采石场",
        ["avg_poland"] = "波兰",
        ["avg_port_novorossiysk"] = "新罗西斯克港",
        ["avg_red_desert"] = "红沙丘",
        ["avg_rheinland"] = "莱茵河畔",
        ["avg_sector_montmedy_snow"] = "马奇诺防线（冬）",
        ["avg_sinai"] = "西奈",
        ["avg_snow_alps"] = "冰冻山口",
        ["avg_soviet_range"] = "2271 试验场",
        ["avg_soviet_suburban"] = "谢韦尔斯克-13",
        ["avg_soviet_suburban_snow"] = "谢韦尔斯克-13（冬）",
        ["avg_stalingrad_factory"] = "斯大林格勒",
        ["avg_sweden"] = "瑞典",
        ["avg_syria"] = "中东",
        ["avg_tunisia_desert"] = "突尼斯（沙漠）",
        ["avg_vietnam_hills"] = "越南山地",
        ["avg_vlaanderen"] = "佛兰德斯",
        ["avg_volokolamsk"] = "沃洛科拉姆斯克",
        ["avg_western_europe"] = "航天发射场",
        ["britain"] = "不列颠（空战）",
        ["bulge"] = "突出部战役（空战）",
        ["hurtgen"] = "许特根（空战）",
        ["korsun"] = "科尔苏恩（空战）",
        ["krymsk"] = "克里木斯克（空战）",
        ["kursk"] = "库尔斯克（空战）",
        ["moscow"] = "莫斯科（空战）",
        ["mozdok"] = "莫兹多克（空战）",
        ["port_moresby"] = "莫尔兹比港（空战）",
        ["ruhr"] = "鲁尔（空战）",
        ["sicily"] = "西西里（空战）"
    };

    public static string FormatMapName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "地图待识别";
        var key = Path.GetFileNameWithoutExtension(path);
        if (MapNames.TryGetValue(key, out var localized)) return localized;

        var trimmed = key;
        foreach (var prefix in new[] { "avg_", "air_", "arcade_" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..];
                break;
            }
        }

        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(trimmed.Replace('_', ' '));
    }

    public static string FormatMissionSummary(string? mapPath, string? mission)
    {
        var rawMap = string.IsNullOrWhiteSpace(mapPath) ? "未记录地图文件" : mapPath;
        if (string.IsNullOrWhiteSpace(mission)) return rawMap;
        return $"{rawMap}\n任务：{mission}";
    }

    public static string FormatByteSize(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0) return "未知";
        double value = bytes.Value;
        if (value < 1024) return $"{bytes.Value} B";
        if (value < 1024 * 1024) return $"{value / 1024:0.#} KB";
        return $"{value / (1024 * 1024):0.##} MB";
    }
}
