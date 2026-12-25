using System.Diagnostics;
using System.Text.Json;
using System.Reflection;
using TigerACT.Host;
using TigerACT.Protocol;

internal sealed partial class HostScenarios
{
    void ValidateLargePostNamazuCopyReturnsQuickly()
    {
        Environment.SetEnvironmentVariable("TIGERACT_ENABLE_TEST_HOOKS", "1");
        var configurePermissions = typeof(HostPluginBridge).GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       typeof(HostPluginBridge).FullName,
                                       "ConfigurePermissions");
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["Clipboard"],
                    },
                    ["postnamazu"]),
            ]);
        var clipboardCompletion = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var configureClipboardWriter = typeof(HostPluginBridge).GetMethod(
                                           "ConfigureClipboardWriterForTests",
                                           BindingFlags.Static | BindingFlags.NonPublic)
                                       ?? throw new MissingMethodException(
                                           typeof(HostPluginBridge).FullName,
                                           "ConfigureClipboardWriterForTests");
        configureClipboardWriter.Invoke(
            null,
            [(Action<string>)(text => clipboardCompletion.TrySetResult(text.Length))]);

        Exception? failure = null;
        var elapsed = TimeSpan.Zero;
        var thread = new Thread(() =>
        {
            try
            {
                using var list = new ListBox();
                list.BeginUpdate();
                for (var index = 0; index < 100_000; index++)
                {
                    list.Items.Add($"PostNamazu smoke log {index:D6}");
                }
                list.EndUpdate();
                var stopwatch = Stopwatch.StartNew();
                HostPluginBridge.CopyPostNamazuLog(list, copyAll: true);
                stopwatch.Stop();
                elapsed = stopwatch.Elapsed;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "PostNamazu 100k copy smoke",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert(
            thread.Join(TimeSpan.FromSeconds(10)),
            "PostNamazu 100k-line copy adapter did not return within ten seconds.");
        if (failure is not null)
        {
            throw new InvalidOperationException(
                "PostNamazu 100k-line copy adapter failed.",
                failure);
        }

        Assert(
            elapsed < TimeSpan.FromSeconds(1),
            $"PostNamazu clipboard enqueue blocked its UI path for {elapsed.TotalMilliseconds:0} ms.");
        Assert(
            clipboardCompletion.Task.Wait(TimeSpan.FromSeconds(5)),
            "PostNamazu 100k-line background text assembly did not complete within five seconds.");
        Assert(
            clipboardCompletion.Task.Result > 2_000_000,
            "PostNamazu 100k-line background clipboard payload was unexpectedly truncated.");
        Environment.SetEnvironmentVariable("TIGERACT_ENABLE_TEST_HOOKS", null);
    }

    void ValidatePostNamazuNativeProcessPermissionGate()
    {
        var configurePermissions = typeof(HostPluginBridge).GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       typeof(HostPluginBridge).FullName,
                                       "ConfigurePermissions");
        var configureGameProcess = typeof(HostPluginBridge).GetMethod(
                                       "ConfigureGameProcess",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       typeof(HostPluginBridge).FullName,
                                       "ConfigureGameProcess");
        var repositoryProperty = typeof(HostPluginBridge).GetProperty(
                                     "FfxivRepository",
                                     BindingFlags.Static | BindingFlags.NonPublic)
                                 ?? throw new MissingMemberException(
                                     typeof(HostPluginBridge).FullName,
                                     "FfxivRepository");
        var repository = repositoryProperty.GetValue(null)
                         ?? throw new InvalidOperationException(
                             "Host FFXIV repository is unavailable.");
        var getProcess = repository.GetType().GetMethod("GetCurrentFFXIVProcess")
                         ?? throw new MissingMethodException(
                             repository.GetType().FullName,
                             "GetCurrentFFXIVProcess");

        configureGameProcess.Invoke(null, [Environment.ProcessId]);
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["GameCommand", "NativeGameMemory"],
                        ["silverdasher"] = ["NativeGameMemory"],
                    },
                    ["postnamazu", "silverdasher"]),
            ]);
        var allowed = (Process?)getProcess.Invoke(repository, null);
        using var silverDasherProcess = HostPluginBridge.GetSilverDasherGameProcess();
        Assert(
            allowed?.Id == Environment.ProcessId,
            "PostNamazu full permission did not expose the exact game process to its original runtime.");
        Assert(
            silverDasherProcess?.Id == Environment.ProcessId &&
            !ReferenceEquals(allowed, silverDasherProcess),
            "SilverDasher did not receive a plugin-scoped Process facade independent from PostNamazu.");

        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["GameCommand"],
                    },
                    ["postnamazu"]),
            ]);
        Assert(
            getProcess.Invoke(repository, null) is null,
            "PostNamazu native process remained visible after NativeGameMemory permission was revoked.");
    }

    void ValidatePostNamazuQueueBreakAllCompatibility()
    {
        var queueIds = (List<string>?)typeof(HostPluginBridge)
                           .GetField(
                               "PostNamazuQueueIds",
                               BindingFlags.Static | BindingFlags.NonPublic)
                           ?.GetValue(null)
                       ?? throw new MissingFieldException(
                           typeof(HostPluginBridge).FullName,
                           "PostNamazuQueueIds");
        var queueLock = typeof(HostPluginBridge).GetField(
                            "PostNamazuQueueLock",
                            BindingFlags.Static | BindingFlags.NonPublic)
                        ?.GetValue(null)
                        ?? throw new MissingFieldException(
                            typeof(HostPluginBridge).FullName,
                            "PostNamazuQueueLock");
        lock (queueLock)
        {
            queueIds.Clear();
            queueIds.AddRange(["ACTCOMPAT_QUEUE_ONE", "ACTCOMPAT_QUEUE_TWO"]);
        }

        HostPluginBridge.BreakPostNamazuQueue("ALL");
        Assert(
            queueIds.Count == 0,
            "PostNamazu stop=all did not preserve the original clear-all queue behavior.");
    }

    async Task ValidatePostNamazuQueueShutdownLifecycleAsync()
    {
        var bridgeType = typeof(HostPluginBridge);
        var configurePermissions = bridgeType.GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       bridgeType.FullName,
                                       "ConfigurePermissions");
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["GameCommand"],
                    },
                    ["postnamazu"]),
            ]);

        BlockingPostNamazuPlugin.Reset();
        HostPluginBridge.SendPostNamazuQueue(
            new BlockingPostNamazuModule(),
            "[{\"C\":\"command\",\"P\":\"shutdown-test\",\"D\":0}]");
        var tasks = (HashSet<Task>?)bridgeType.GetField(
                        "PostNamazuQueueTasks",
                        BindingFlags.Static | BindingFlags.NonPublic)
                    ?.GetValue(null)
                    ?? throw new MissingFieldException(bridgeType.FullName, "PostNamazuQueueTasks");
        Assert(
            BlockingPostNamazuPlugin.Started.Wait(TimeSpan.FromSeconds(1)) &&
            SpinWait.SpinUntil(
                () =>
                {
                    lock (tasks)
                    {
                        return tasks.Count == 1;
                    }
                },
                TimeSpan.FromSeconds(1)),
            "The compatibility bridge did not track its PostNamazu queue task.");

        var stop = bridgeType.GetMethod(
                       "StopPostNamazuQueuesAsync",
                       BindingFlags.Static | BindingFlags.NonPublic)
                   ?? throw new MissingMethodException(
                       bridgeType.FullName,
                       "StopPostNamazuQueuesAsync");
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var allTasksStopped = await ((Task<bool>?)stop.Invoke(null, null)
                ?? throw new InvalidOperationException("PostNamazu shutdown returned no task."));
            stopwatch.Stop();
            Assert(
                !allTasksStopped && stopwatch.Elapsed < TimeSpan.FromSeconds(3),
                "PostNamazu shutdown did not report a long synchronous action still using the plugin runtime.");

            var hostProgramSource = File.ReadAllText(Path.Combine(
                FindProjectRoot(), "src", "TigerACT.Host", "Program.cs"));
            Assert(
                hostProgramSource.Contains("if (postNamazuQueuesStopped &&", StringComparison.Ordinal) &&
                hostProgramSource.Contains("pluginRuntime?.Dispose();", StringComparison.Ordinal),
                "Host shutdown can still dispose the plugin runtime while a PostNamazu action is executing.");
        }
        finally
        {
            BlockingPostNamazuPlugin.Release.Set();
        }

        Assert(
            SpinWait.SpinUntil(
                () =>
                {
                    lock (tasks)
                    {
                        return tasks.Count == 0;
                    }
                },
                TimeSpan.FromSeconds(2)),
            "The long synchronous PostNamazu action remained tracked after it was released.");
    }

    void ValidatePostNamazuMarkPayloadNormalization()
    {
        const string triggernometryPayload =
            "{\"ActorID\":\"0x10021EE7\",\"MarkType\":\"attack1\",\"LocalOnly\":true}";
        var normalized = HostPluginBridge.NormalizePostNamazuMarkPayload(triggernometryPayload);
        using var document = JsonDocument.Parse(normalized);
        Assert(
            document.RootElement.GetProperty("ActorID").GetUInt32() == 0x10021EE7,
            "Triggernometry's hexadecimal entity ID was not normalized for PostNamazu UInt32 deserialization.");

        const string numericPayload =
            "{\"ActorID\":3758096384,\"MarkType\":\"attack1\",\"LocalOnly\":true}";
        Assert(
            HostPluginBridge.NormalizePostNamazuMarkPayload(numericPayload) == numericPayload,
            "An already numeric PostNamazu ActorID payload was unexpectedly rewritten.");

        try
        {
            _ = HostPluginBridge.NormalizePostNamazuMarkPayload(
                "{\"ActorID\":\"0xNOT_HEX\",\"MarkType\":\"attack1\"}");
            throw new InvalidOperationException(
                "An invalid hexadecimal PostNamazu ActorID was accepted.");
        }
        catch (InvalidDataException)
        {
            // Expected: malformed ActorIDs must fail closed before entering the native runtime.
        }
    }

    void ValidatePostNamazu1366And1367SurfaceCompatibility()
    {
        var rewriter = typeof(HostPluginBridge).Assembly.GetType(
                           "TigerACT.Host.LegacyAssemblyRewriter")
                       ?? throw new TypeLoadException(
                           "TigerACT.Host.LegacyAssemblyRewriter");
        var validate = rewriter.GetMethod(
                           "ValidatePostNamazuActionSurface",
                           BindingFlags.Static | BindingFlags.NonPublic)
                       ?? throw new MissingMethodException(
                           rewriter.FullName,
                           "ValidatePostNamazuActionSurface");
        string[] currentModules =
        [
            "PostNamazu.Actions.Command",
            "PostNamazu.Actions.Mark",
            "PostNamazu.Actions.Preset",
            "PostNamazu.Actions.Queue",
            "PostNamazu.Actions.SendKey",
            "PostNamazu.Actions.WayMark",
        ];
        string[] legacyModules =
        [
            .. currentModules,
            "PostNamazu.Actions.NormalCommand",
        ];
        string[] commonCommands =
        [
            "PostNamazu.Actions.Command.DoTextCommand:command",
            "PostNamazu.Actions.Command.DoTextCommand:DoTextCommand",
            "PostNamazu.Actions.Mark.DoMarking:mark",
            "PostNamazu.Actions.Preset.DoInsertPreset:preset",
            "PostNamazu.Actions.Preset.DoInsertPreset:DoInsertPreset",
            "PostNamazu.Actions.Queue.DoQueue:queue",
            "PostNamazu.Actions.Queue.DoQueue:DoQueueActions",
            "PostNamazu.Actions.Queue.BreakQueue:stop",
            "PostNamazu.Actions.Queue.BreakQueue:break",
            "PostNamazu.Actions.Queue.BreakQueue:BreakQueueActions",
            "PostNamazu.Actions.SendKey.DoSendKey:sendkey",
            "PostNamazu.Actions.WayMark.DoWaymarks:place",
            "PostNamazu.Actions.WayMark.DoWaymarks:DoWaymarks",
        ];
        string[] currentCommands =
        [
            .. commonCommands,
            "PostNamazu.Actions.Command.DoNormalTextCommand:normalcommand",
            "PostNamazu.Actions.Command.DoNormalTextCommand:DoNormalTextCommand",
        ];
        string[] legacyCommands =
        [
            .. commonCommands,
            "PostNamazu.Actions.NormalCommand.DoNormalTextCommand:normalcommand",
            "PostNamazu.Actions.NormalCommand.DoNormalTextCommand:DoNormalTextCommand",
        ];

        Invoke(currentModules, currentCommands);
        Invoke(legacyModules, legacyCommands);

        var mixedSurfaceRejected = false;
        try
        {
            Invoke(currentModules, legacyCommands);
        }
        catch (InvalidOperationException)
        {
            mixedSurfaceRejected = true;
        }

        Assert(
            mixedSurfaceRejected,
            "PostNamazu surface validation accepted mismatched 1.3.6.6/1.3.6.7 command owners.");

        void Invoke(string[] modules, string[] commands)
        {
            try
            {
                validate.Invoke(null, [modules, commands]);
            }
            catch (TargetInvocationException exception)
                when (exception.InnerException is InvalidOperationException inner)
            {
                throw inner;
            }
        }
    }

    async Task ValidatePostNamazuQueueExecutionLifecycleAsync()
    {
        var bridgeType = typeof(HostPluginBridge);
        var configurePermissions = bridgeType.GetMethod(
                                       "ConfigurePermissions",
                                       BindingFlags.Static | BindingFlags.NonPublic)
                                   ?? throw new MissingMethodException(
                                       bridgeType.FullName,
                                       "ConfigurePermissions");
        configurePermissions.Invoke(
            null,
            [
                new HostPermissionSnapshot(
                    new Dictionary<string, IReadOnlyList<string>>
                    {
                        ["postnamazu"] = ["GameCommand"],
                    },
                    ["postnamazu"]),
            ]);

        var tasks = (HashSet<Task>?)bridgeType.GetField(
                        "PostNamazuQueueTasks",
                        BindingFlags.Static | BindingFlags.NonPublic)
                    ?.GetValue(null)
                    ?? throw new MissingFieldException(bridgeType.FullName, "PostNamazuQueueTasks");
        var taskLock = bridgeType.GetField(
                           "PostNamazuTaskLock",
                           BindingFlags.Static | BindingFlags.NonPublic)
                       ?.GetValue(null)
                       ?? throw new MissingFieldException(bridgeType.FullName, "PostNamazuTaskLock");
        bool QueuesFinished()
        {
            lock (taskLock)
            {
                return tasks.Count == 0;
            }
        }

        RecordingPostNamazuPlugin.Reset();
        HostPluginBridge.SendPostNamazuQueue(
            new RecordingPostNamazuModule(),
            "[{\"C\":\"qid\",\"P\":\"ACTCOMPAT_CANCEL\",\"D\":0}," +
            "{\"C\":\"command\",\"P\":\"must-not-run\",\"D\":500}]");
        var queueIds = (List<string>?)bridgeType.GetField(
                           "PostNamazuQueueIds",
                           BindingFlags.Static | BindingFlags.NonPublic)
                       ?.GetValue(null)
                       ?? throw new MissingFieldException(bridgeType.FullName, "PostNamazuQueueIds");
        var queueLock = bridgeType.GetField(
                            "PostNamazuQueueLock",
                            BindingFlags.Static | BindingFlags.NonPublic)
                        ?.GetValue(null)
                        ?? throw new MissingFieldException(bridgeType.FullName, "PostNamazuQueueLock");
        Assert(
            SpinWait.SpinUntil(
                () =>
                {
                    lock (queueLock)
                    {
                        return queueIds.Contains("ACTCOMPAT_CANCEL");
                    }
                },
                TimeSpan.FromSeconds(1)),
            "PostNamazu queue did not register its qid before the delayed action.");
        HostPluginBridge.BreakPostNamazuQueue("ACTCOMPAT_CANCEL");
        Assert(
            SpinWait.SpinUntil(QueuesFinished, TimeSpan.FromSeconds(2)) &&
            RecordingPostNamazuPlugin.Invocations.IsEmpty,
            "PostNamazu qid cancellation still dispatched a delayed action.");

        HostPluginBridge.SendPostNamazuQueue(
            new RecordingPostNamazuModule(),
            "[{\"C\":\"qid\",\"P\":\"ACTCOMPAT_RESTART\",\"D\":0}," +
            "{\"C\":\"command\",\"P\":\"first\",\"D\":0}]");
        Assert(
            SpinWait.SpinUntil(
                () => RecordingPostNamazuPlugin.Invocations.Count == 1 && QueuesFinished(),
                TimeSpan.FromSeconds(2)),
            "PostNamazu queue did not finish its first run.");
        HostPluginBridge.SendPostNamazuQueue(
            new RecordingPostNamazuModule(),
            "[{\"C\":\"qid\",\"P\":\"ACTCOMPAT_RESTART\",\"D\":0}," +
            "{\"C\":\"command\",\"P\":\"second\",\"D\":0}]");
        Assert(
            SpinWait.SpinUntil(
                () => RecordingPostNamazuPlugin.Invocations.Count == 2 && QueuesFinished(),
                TimeSpan.FromSeconds(2)) &&
            RecordingPostNamazuPlugin.Invocations.Select(call => call.Payload)
                .SequenceEqual(["first", "second"]),
            "PostNamazu queue could not restart a completed qid in order.");

        await Task.CompletedTask;
    }
}
