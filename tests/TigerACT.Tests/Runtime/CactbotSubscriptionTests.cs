using System.Reflection;
using System.Runtime.CompilerServices;
using Advanced_Combat_Tracker;
using Newtonsoft.Json.Linq;
using RainbowMage.OverlayPlugin;
using RainbowMage.OverlayPlugin.EventSources;
using RainbowMage.OverlayPlugin.MemoryProcessors;

internal static class CactbotSubscriptionTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run()
    {
        using var container = new TinyIoCContainer();
        container.Register<ILogger>(DispatchProxy.Create<ILogger, NoOpPluginLogProxy>());
        var dispatchType = typeof(EventSourceBase).Assembly.GetType("RainbowMage.OverlayPlugin.EventDispatcher", true)!;
        var dispatcher = Activator.CreateInstance(dispatchType, container)!;
        container.Register(dispatchType, dispatcher);
        var source = new CactbotEventSource(container);
        var state = new TestGameState();
        typeof(CactbotEventSource).GetField("dalamudGameState", Private)!.SetValue(source, state);
        var events = new List<string>();
        var subscribe = dispatcher.GetType().GetMethod("Subscribe")!;
        var receiver = DispatchProxy.Create(subscribe.GetParameters()[1].ParameterType, typeof(UiFixtureProxy));
        ((UiFixtureProxy)receiver).Handler = (m, args) =>
        {
            if (m.Name == "HandleEvent")
            {
                var data = (JObject)args[0]!;
                foreach (var line in data["detail"]!["logs"]!)
                    events.Add(data["type"] + ":" + line);
            }
            return m.Name == "get_Name" ? "Test" : null;
        };
        void Emit(bool import, string value) => typeof(CactbotEventSource).GetMethod("OnLogLineRead", Private)!
            .Invoke(source, [import, new LogLineEventArgs(value, 0, DateTime.Now, "Test", false, "Plugin")]);
        int Tick() => (int)typeof(CactbotEventSource).GetMethod("SendFastRateEvents", Private)!.Invoke(source, null)!;
        var previous = ActGlobals.oFormActMain;
        try
        {
            var form = (FormActMain)RuntimeHelpers.GetUninitializedObject(typeof(FormActMain));
            GC.SuppressFinalize(form);
            form.CurrentZone = "Test";
            ActGlobals.oFormActMain = form;
            for (var i = 0; i < 1000; i++) Emit(false, "idle");
            if (Tick() < 250 || state.Reads != 0) throw new Exception("Idle Cactbot polled the game.");
            subscribe.Invoke(dispatcher, [CactbotEventSource.LogEvent, receiver]);
            subscribe.Invoke(dispatcher, [CactbotEventSource.ImportLogEvent, receiver]);
            Emit(false, "live");
            Emit(true, "history");
            if (Tick() > 30) throw new Exception("Active Cactbot failed to resume fast polling.");
            Tick();
            Tick();
            if (!events.SequenceEqual(["onLogEvent:live", "onImportLogEvent:history"]))
                throw new Exception("Cactbot queues were mixed or repeated.");
            dispatcher.GetType().GetMethod("UnsubscribeAll")!.Invoke(dispatcher, [receiver]);
            var before = state.Reads;
            if (Tick() < 250 || state.Reads != before) throw new Exception("Inactive Cactbot continued polling.");
            Console.WriteLine("PASS  Cactbot idle, subscription, live/import routing and disconnect");
        }
        finally
        {
            source.Dispose();
            ActGlobals.oFormActMain = previous;
        }
    }

    private sealed class TestGameState : IDalamudGameStateProvider
    {
        public int Reads;
        public DalamudGameStateSnapshot Snapshot
        {
            get
            {
                Reads++;
                return new(true, true, false, null!, []);
            }
        }
    }
}
