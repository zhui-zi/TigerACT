namespace TigerACT.Meter;

internal sealed class MeterNpcNames
{
    private readonly string[] names =
    [
        "阿尔菲诺", "阿莉塞", "可露儿", "桑克瑞德", "于里昂热", "莉瑟", "塔塔露", "敏菲利亚",
        "奥尔什方", "艾默里克", "伊塞勒", "露琪亚", "埃马内兰", "希尔达", "弗朗塞尔", "希斯拉德",
        "夕雾", "飞燕", "豪雪", "算盘", "其日娜", "朵尔格诺", "雏芥子", "时雨",
        "西德", "比格斯", "魏吉", "尼禄", "盖乌斯", "劳班", "皮平", "梅尔维布",
        "水晶公", "阿尔法", "盖娅", "维涅斯", "赫尔墨斯", "特弥斯", "梅蒂恩", "尼答娜",
        "埃伦维尔", "斯菲因", "古鲁加", "瓦尔桑", "柯纳", "尤卢斯", "富尔什诺", "戈德伯特",
        "伊达", "帕帕力莫", "帕帕夏恩", "玛托雅", "罗薇娜", "塔塔拉姆", "里奥尔", "伊尔伯德",
        "芙朵拉", "夜露", "朝阳", "汉考克", "玛格奈", "小春", "马兀赤", "湛水",
        "弗雷", "莉艾勒", "密斯托", "泽菲兰", "莉维亚", "利奥法德", "克莱门丝", "特奥莫桑",
        "哈迪斯", "阿尔博特", "鲁纳尔", "泰丝琳", "赛特", "艾达琳", "莱楠", "瓦里卡",
        "塞埃拉", "盖罗尔特", "杰西", "希尔菲", "可可布奇", "菈菈伊", "艾莉亚", "桑松",
        "阿诺古", "科诺古", "康拉德", "马克西马", "梅弗里德", "威尔雷德", "阿尔迪斯", "巴德龙",
        "纱都", "法丹尼尔", "艾达", "高贝扎", "弗栗多", "欧米茄", "欧提斯", "阿尔戈斯",
        "梦明威", "聆听威", "命名威", "生命威", "查明威", "发明威", "歌鸣威", "布丁威",
        "朱雀", "白虎", "青龙", "玄武", "无双斋", "绯桐", "宝山", "阳山",
    ];

    private readonly Dictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);
    private int next;

    internal Guid EncounterId { get; }

    internal MeterNpcNames(Guid encounterId)
    {
        EncounterId = encounterId;
        Random.Shared.Shuffle(names);
    }

    internal string Get(string id, string name)
    {
        var key = string.IsNullOrWhiteSpace(id) ? name : id;
        if (aliases.TryGetValue(key, out var alias)) return alias;

        do
        {
            var cycle = next / names.Length;
            var npc = names[next++ % names.Length];
            alias = cycle == 0 ? npc : $"{npc} {cycle + 1}";
        } while (alias == name);

        aliases.Add(key, alias);
        return alias;
    }
}
