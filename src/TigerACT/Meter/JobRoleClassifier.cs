namespace TigerACT.Meter;

internal static class JobRoleClassifier
{
    private static readonly HashSet<string> Healers = new(StringComparer.OrdinalIgnoreCase)
    {
        "CNJ", "WHM", "SCH", "AST", "SGE",
    };

    public static bool IsHealer(string job)
        => Healers.Contains(JobDisplayFormatter.NormalizeJobCode(job));
}
