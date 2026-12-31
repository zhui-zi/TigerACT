namespace TigerACT.ActRuntime;

internal static class DefenseCatalog
{
    internal static readonly HashSet<string> DefensiveStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rampart", "铁壁", "Shadow Wall", "暗影墙", "Shadowed Vigil", "暗影卫", "Nebula", "星云",
        "Great Nebula", "大星云", "Sentinel", "预警", "Guardian", "极致防御", "Vengeance", "复仇",
        "Damnation", "戮罪", "Heart of Light", "光之心", "Dark Missionary", "暗黑布道",
        "Divine Veil", "圣光幕帘", "Shake It Off", "摆脱", "Temperance", "节制", "Kerachole", "坚角清汁",
        "Holos", "整体论", "Panhaima", "泛输血", "Sacred Soil", "野战治疗阵", "Expedience", "Expedient",
        "Desperate Measures", "疾风怒涛之计", "怒涛之计", "Collective Unconscious", "命运之轮",
        "Troubadour", "行吟", "Tactician", "策动", "Shield Samba", "防守之桑巴", "Magick Barrier", "抗死",
        "Galvanize", "鼓舞", "Eukrasian Prognosis", "均衡预后", "Eukrasian Diagnosis", "均衡诊断",
    };
    internal static readonly HashSet<string> OffensiveDebuffs = new(StringComparer.OrdinalIgnoreCase)
        { "Feint", "牵制", "Addle", "昏乱", "Reprisal", "雪仇", "Dismantle", "武装解除" };
}
