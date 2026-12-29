using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using FFXIV_ACT_Plugin.Common;
using FFXIV_ACT_Plugin.Config;
using FFXIV_ACT_Plugin.Parse;
using FFXIV_ACT_Plugin.Resource;
using Microsoft.MinIoC;

namespace TigerACT.ActRuntime;

// The source on a status-zero tick is not the owner of the entire amount.
// Use an isolated ACT parser with a private report sink, never the live ACT form.
internal sealed class ImportedPeriodicDamage : IReportCombatData, IDisposable
{
    private readonly Container services;
    private readonly ParseMediator parser;
    private DateTime tickTime;
    private uint tickTarget;
    private List<PeriodicDamageShare>? tickShares;
    private bool disposed;
    internal PeriodicEffectTracker Effects { get; }

    public ImportedPeriodicDamage()
    {
        var plugin = new FFXIV_ACT_Plugin.FFXIV_ACT_Plugin();
        // The offline loader also needs the Machina build supplied by IINACT.
        var context = AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly)!;
        static Assembly? ResolveMachina(AssemblyLoadContext _, AssemblyName name) =>
            name.Name == "Machina.FFXIV" ? typeof(Machina.FFXIV.GameRegion).Assembly : null;
        context.Resolving += ResolveMachina;
        try { plugin.ConfigureIOC(); }
        finally { context.Resolving -= ResolveMachina; }
        services = plugin._iocContainer;
        try
        {
            services.Register(typeof(IReportCombatData), () => this);
            var settings = services.Resolve<ISettingsMediator>();
            settings.ParseSettings = new ParseSettings { LanguageID = Language.Chinese, ParseFilter = ParseFilterMode.None };
            var definitions = services.Resolve<IDefinitionRepository>();
            definitions.LoadResources();
            Effects = PeriodicEffectTracker.Damage(definitions);
            ((ActionList)services.Resolve<IActionList>()).LoadActionCategories();
            services.Resolve<IStatusList>().LoadResources();
            parser = services.Resolve<ParseMediator>();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Reset()
    {
        // The fallback parser must not reuse effects from a cleared or abandoned pull.
        Effects.Clear();
        parser.LogFileChanged(true);
    }

    public void Observe(DateTimeOffset time, string line)
        => parser.BeforeLogLineRead(true, time.LocalDateTime, line);

    public List<PeriodicDamageShare>? ReadShares(DateTimeOffset time, string line, string target)
    {
        if (!uint.TryParse(target, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out tickTarget) || tickTarget == 0)
            return null;
        tickTime = time.LocalDateTime;
        try
        {
            Observe(time, line);
            // Resolve this tick while its effects are still active. The next line may
            // remove them at the same timestamp or arrive after the matching window.
            var state = parser._importEnvironmentState;
            if (state.LastLineTimestamp < DateTime.MaxValue.AddSeconds(-2))
                parser._deferredEventProcessor.Process(state, state.LastLineTimestamp.AddSeconds(2));
            return Effects.DamageShares(ParsedLogLine.FormatActorId(tickTarget), time) ?? tickShares;
        }
        finally
        {
            tickTarget = 0;
            tickShares = null;
        }
    }

    public void AddDoTEntry(EnvironmentState state, DateTime timestamp, uint sourceId, uint targetId,
        DoTEffectEntry entry, bool isHoT)
    {
        if (!isHoT && entry.Amount > 0 && tickTarget != 0 && targetId == tickTarget && timestamp == tickTime)
            (tickShares ??= []).Add(new(ParsedLogLine.FormatActorId(sourceId), entry.ActionName, entry.Amount, entry.IsCritical, entry.IsDh));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        services.Dispose();
    }

    // Direct effects, healing and deaths are already accounted for by the raw log reader.
    public void AddDamageEntry(EnvironmentState state, DateTime at, uint source, uint target, DamageEffectEntry entry) { }
    public void AddHealEntry(EnvironmentState state, DateTime at, uint source, uint target, HealEffectEntry entry) { }
    public void AddDeathEntry(EnvironmentState state, DateTime at, uint source, uint target) { }
    public void AddStatusEffect(EnvironmentState state, DateTime at, string name, uint source, uint target,
        double duration, ushort param, byte? extra0, byte? extra1, byte? extra2) { }
    public void AddCancelEntry(EnvironmentState state, DateTime at, uint source, uint target, string name,
        string type, bool isHeal, bool isDamage) { }
    public void AddActionEntry(EnvironmentState state, DateTime at, uint source, uint target, string name) { }
    public void AddDamageShieldEntry(EnvironmentState state, DateTime at, DamageShieldEntry entry) { }
    public void AddResourceEntry(EnvironmentState state, DateTime at, uint source, uint target, ResourceEffectEntry entry) { }
    public void ChangeTerritory(string name) { }
    public void EchoCommand(string command) { }
    public void StopCombat(bool export) { }
}
