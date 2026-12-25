using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using Unscrambler;
using Unscrambler.Constants;
using Unscrambler.Unscramble;
using Unscrambler.Unscramble.Versions;

namespace IINACT.Network;

public unsafe class ZoneDownHookManager : IDisposable
{
    private const string OpcodeKeyTableSignature = "?? ?? ?? 2B C8 ?? 8B ?? 8A ?? ?? ?? ?? 41 81";
    private const string Global755Hotfix2GameVersion = "2026.08.11.0000.0000";
    private const string Chinese755HotfixGameVersion = "2026.08.05.0000.0000";
    private const string Game756Version = "2026.09.01.0000.0000";
    private const string Game756HotfixVersion = "2026.09.15.0000.0000";
    private const string Game757Version = "2026.10.06.0000.0000";
    // CN and Global share the 7.58 build number, but the CN executable keeps its key table at a
    // different RVA (0x231F9A0 vs Unscrambler's Global 0x2322350), so CN still scans it at runtime.
    private const string Game758Version = "2026.11.03.0000.0000";
    // 7.58 hotfix on Global, 7.59 on CN: one build number again, and the 19 scrambled opcodes
    // are the same in both regions (Unscrambler 7.58.1 vs the CN 2026.11.25 opcode dump).
    // The CN key table address has not been measured, so CN keeps scanning it at runtime.
    private const string Game758HotfixVersion = "2026.11.25.0000.0000";
    private readonly int[] opcodeKeyTable;
    private readonly byte[] keys = new byte[3];
    
    private readonly INotificationManager notificationManager;
	private delegate nuint DownPrototype(byte* data, byte* a2, nuint a3, nuint a4, nuint a5);
	
	private readonly Hook<DownPrototype> zoneDownHook;
    
	private readonly SimpleBuffer buffer;
    
    private readonly VersionConstants versionConstants;
    private readonly IUnscrambler unscrambler;

	public ZoneDownHookManager(
        INotificationManager notificationManager,
		IGameInteropProvider hooks)
    {
        this.notificationManager = notificationManager;
		buffer = new SimpleBuffer(1024 * 1024);
        // Scan results are rebased to the live module, so the temporary image
        // is no longer needed after setup, including a failed hook initialization.
        using var multiScanner = new MultiSigScanner();
        var moduleBase = multiScanner.Module.BaseAddress;
        
        var version = GetRunningGameVersion().Trim();
        var region = Machina.FFXIV.Headers.Opcodes.OpcodeManager.Instance.GameRegion;
        if (CanUseBundledVersionConstants(region, version))
        {
            Plugin.Log.Information(
                "[ZoneDownHookManager] Using bundled Unscrambler constants for {Version} ({Region})",
                version,
                region);
            versionConstants = VersionConstants.ForGameVersion(version);
            unscrambler = UnscramblerFactory.ForGameVersion(version);
        }
        else
        {
            var (opcodeKeyTableOffset, opcodeKeyTableSize) = FindOpcodeKeyTable(
                moduleBase,
                multiScanner.Module.ModuleMemorySize);

            if (CanUseGlobalRuntimeVersionConstants(region, version, opcodeKeyTableSize))
            {
                versionConstants = GetGlobalRuntimeVersionConstant(
                    version,
                    opcodeKeyTableOffset,
                    opcodeKeyTableSize);
                unscrambler = new Unscrambler73();
                unscrambler.Initialize(versionConstants);
                Plugin.Log.Information(
                    "[ZoneDownHookManager] Using verified Unscrambler 7.55h2 opcodes with the " +
                    "runtime-discovered Global key table for {Version}: offset {Offset:X}, size {Size}",
                    version,
                    opcodeKeyTableOffset,
                    opcodeKeyTableSize);
            }
            else if (CanUseChineseRuntimeVersionConstants(region, version, opcodeKeyTableSize))
            {
                versionConstants = GetChineseRuntimeVersionConstant(
                    version,
                    opcodeKeyTableOffset,
                    opcodeKeyTableSize);
                unscrambler = new Unscrambler73();
                unscrambler.Initialize(versionConstants);
                Plugin.Log.Information(
                    "[ZoneDownHookManager] Using verified Unscrambler opcodes with the runtime-discovered " +
                    "Chinese key table for {Version}: offset {Offset:X}, size {Size}",
                    version,
                    opcodeKeyTableOffset,
                    opcodeKeyTableSize);
            }
            else
            {
                Plugin.Log.Warning(
                    "[ZoneDownHookManager] No ranking-safe Unscrambler profile for {Version} ({Region}); " +
                    "using runtime fallback constants. Combat parsing may continue, but FF Logs rankings are not guaranteed.",
                    version,
                    region);
                versionConstants = GetFallbackVersionConstant(opcodeKeyTableOffset, opcodeKeyTableSize);
                unscrambler = new Unscrambler73();
                unscrambler.Initialize(versionConstants);
                notificationManager.AddNotification(new Notification
                {
                    Title = "ACT 网络兼容性警告",
                    Content = $"当前游戏版本 {version} 没有经过验证的解混淆配置；已启用兼容兜底。" +
                              "解析会继续尝试，但数据完整性及新日志的 FF Logs 排名有效性无法保证。",
                    Type = NotificationType.Warning,
                });
            }
        }
        
        var rawOpcodeKeyTable = new byte[versionConstants.OpcodeKeyTableSize];
        opcodeKeyTable = new int[rawOpcodeKeyTable.Length / 4];
        Marshal.Copy(moduleBase + (nint)versionConstants.OpcodeKeyTableOffset, rawOpcodeKeyTable, 0, rawOpcodeKeyTable.Length);
        Plugin.Log.Debug("[ZoneDownHookManager] raw opcode key table {@Data} (length: {Length})", rawOpcodeKeyTable, rawOpcodeKeyTable.Length);
        for (var i = 0; i < rawOpcodeKeyTable.Length; i += 4)
            opcodeKeyTable[i / 4] = BitConverter.ToInt32(rawOpcodeKeyTable, i);

        var zoneDownAddress = ZoneDownSignatureResolver.Resolve(version, multiScanner.ScanText);
		zoneDownHook = hooks.HookFromAddress<DownPrototype>(zoneDownAddress, ZoneDownDetour);

        Enable();
    }

    private static bool CanUseBundledVersionConstants(
        Machina.FFXIV.GameRegion region,
        string version)
    {
        return region == Machina.FFXIV.GameRegion.Global &&
               VersionConstants.Constants.ContainsKey(version);
    }

    private static bool CanUseChineseRuntimeVersionConstants(
        Machina.FFXIV.GameRegion region,
        string version,
        int opcodeKeyTableSize)
    {
        return region == Machina.FFXIV.GameRegion.Chinese &&
               (version == Chinese755HotfixGameVersion || version == Game756Version ||
                version == Game756HotfixVersion || version == Game757Version ||
                version == Game758Version || version == Game758HotfixVersion) &&
               VersionConstants.Constants.TryGetValue(version, out var bundled) &&
               bundled.OpcodeKeyTableSize == opcodeKeyTableSize &&
               bundled.ObfuscatedOpcodes.Count == 19 &&
               bundled.ObfuscatedOpcodes.Values.All(opcode => opcode != 0);
    }

    private static bool CanUseGlobalRuntimeVersionConstants(
        Machina.FFXIV.GameRegion region,
        string version,
        int opcodeKeyTableSize)
    {
        return region == Machina.FFXIV.GameRegion.Global &&
               version == Global755Hotfix2GameVersion &&
               opcodeKeyTableSize == 77 * sizeof(int);
    }

    private static VersionConstants GetGlobalRuntimeVersionConstant(
        string version,
        uint opcodeKeyTableOffset,
        int opcodeKeyTableSize)
    {
        // Keep the exact verified h2 opcodes as a runtime-address fallback. Normally
        // Unscrambler.XIV 7.55.2 supplies this profile directly.
        return new VersionConstants
        {
            GameVersion = version,
            OpcodeKeyTableOffset = opcodeKeyTableOffset,
            OpcodeKeyTableSize = opcodeKeyTableSize,
            ObfuscatedOpcodes = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["PlayerSpawn"] = 0x32D,
                ["NpcSpawn"] = 0x0E9,
                ["NpcSpawn2"] = 0x21C,
                ["ActionEffect01"] = 0x371,
                ["ActionEffect08"] = 0x3C8,
                ["ActionEffect16"] = 0x1AF,
                ["ActionEffect24"] = 0x35A,
                ["ActionEffect32"] = 0x3D5,
                ["StatusEffectList"] = 0x2EC,
                ["StatusEffectList3"] = 0x263,
                ["Examine"] = 0x097,
                ["UpdateGearset"] = 0x173,
                ["UpdateParty"] = 0x3E4,
                ["ActorControl"] = 0x096,
                ["ActorCast"] = 0x136,
                ["UnknownEffect01"] = 0x33C,
                ["UnknownEffect16"] = 0x1D8,
                ["ActionEffect02"] = 0x2F4,
                ["ActionEffect04"] = 0x3AD,
            },
        };
    }

    private static VersionConstants GetChineseRuntimeVersionConstant(
        string version,
        uint opcodeKeyTableOffset,
        int opcodeKeyTableSize)
    {
        var bundled = VersionConstants.ForGameVersion(version);
        // Verified CN 7.55h1/7.56/7.56h1/7.57/7.58/7.59 opcodes match Global, but executable RVAs do not.
        // ZoneDown only needs those opcodes and the key table discovered from the running process.
        return new VersionConstants
        {
            GameVersion = version,
            OpcodeKeyTableOffset = opcodeKeyTableOffset,
            OpcodeKeyTableSize = opcodeKeyTableSize,
            ObfuscatedOpcodes = new Dictionary<string, int>(bundled.ObfuscatedOpcodes, StringComparer.Ordinal),
        };
    }

    private static (uint Offset, int Size) FindOpcodeKeyTable(nint moduleBase, long moduleSize)
    {
        var onReceivePacketAddress = PacketDispatcher.GetOnReceivePacketAddress();
        Plugin.Log.Debug($"[ZoneDownHookManager] GetOnReceivePacketAddress: {onReceivePacketAddress:X}");
        var opcodeKeyTableIns = MultiSigScanner.Scan(
            onReceivePacketAddress,
            0x1000,
            OpcodeKeyTableSignature);
        var bytes = new byte[13];
        Marshal.Copy(opcodeKeyTableIns, bytes, 0, bytes.Length);
        var opcodeKeyTableOffset = BitConverter.ToUInt32(bytes, 9);
        var opcodeKeyTableAddress = moduleBase + (nint)opcodeKeyTableOffset;
        const int searchRange = 0x1000;
        var memory = new byte[searchRange];
        Marshal.Copy(opcodeKeyTableAddress, memory, 0, searchRange);

        var opcodeKeyTableSize = 0;
        while (!IsModulePointer(memory, opcodeKeyTableSize, moduleBase, moduleSize))
        {
            opcodeKeyTableSize += 4;
            if (opcodeKeyTableSize > searchRange)
                throw new Exception("Opcode key table size is too large");
        }

        if (opcodeKeyTableSize >= 4 &&
            memory[opcodeKeyTableSize - 1] == 0 &&
            memory[opcodeKeyTableSize - 2] == 0 &&
            memory[opcodeKeyTableSize - 3] == 0 &&
            memory[opcodeKeyTableSize - 4] == 0)
        {
            Plugin.Log.Debug("Uneven padded length for opcode key table");
            opcodeKeyTableSize -= 4;
        }

        if (opcodeKeyTableSize <= 0 || opcodeKeyTableSize % sizeof(int) != 0)
            throw new Exception($"Invalid opcode key table size: {opcodeKeyTableSize}");

        Plugin.Log.Debug(
            "[ZoneDownHookManager] opcodeKeyTableOffset {Offset:X}, opcodeKeyTableSize {Size:X}",
            opcodeKeyTableOffset,
            opcodeKeyTableSize);
        return (opcodeKeyTableOffset, opcodeKeyTableSize);
    }
    
    private static bool IsModulePointer(ReadOnlySpan<byte> memory, int offset, nint moduleBase, long moduleSize)
    {
        if (offset + 8 > memory.Length) return false;
        var ptr = BitConverter.ToUInt64(memory.Slice(offset));
        return ptr >= (ulong)moduleBase && ptr < (ulong)(moduleBase + moduleSize);
    }

	public void Enable()
    {
        UpdateKeys();
		zoneDownHook?.Enable();
	}
    
    private void UpdateKeys()
    {
        var dispatcher = PacketDispatcher.GetInstance();
        
        if (dispatcher != null)
        {
            var gameRandom = dispatcher->GameRandom;
            var packetRandom = dispatcher->LastPacketRandom;
            byte key0 = 0, key1 = 0, key2 = 0;
            
            var obfuscationKeysLoaded = dispatcher->Key0 >= gameRandom + packetRandom;

            if (obfuscationKeysLoaded)
            {
                key0 = (byte)(dispatcher->Key0 - gameRandom - packetRandom);
                key1 = (byte)(dispatcher->Key1 - gameRandom - packetRandom);
                key2 = (byte)(dispatcher->Key2 - gameRandom - packetRandom);	
            }
            
            if (key0 != keys[0] || key1 != keys[1] || key2 != keys[2])
            {
                keys[0] = key0;
                keys[1] = key1;
                keys[2] = key2;    
                Plugin.Log.Debug($"[UpdateKeys] keys {dispatcher->Key0}, {dispatcher->Key1}, {dispatcher->Key2}");
                Plugin.Log.Debug($"[UpdateKeys] game random {dispatcher->GameRandom}, packet random {dispatcher->LastPacketRandom}");
            }
        }
        else
        {
            Plugin.Log.Warning("[UpdateKeys] Dispatcher was null, so not initializing keys");
        }
    }
	
	public void Disable()
	{
		zoneDownHook?.Disable();
	}
	
	public void Dispose()
	{
		Disable();
		zoneDownHook?.Dispose();
	}
    
    private void SendNotification(string content)
    {
        notificationManager.AddNotification(new Notification
        {
            Content = content,
            Title = "IINACT", 
        });
        Plugin.Log.Debug($"[SendNotification] {content}");
    }
    
    private nuint ZoneDownDetour(byte* data, byte* a2, nuint a3, nuint a4, nuint a5)
    {
	    var ret = zoneDownHook.Original(data, a2, a3, a4, a5);

	    var packetOffset = *(uint*)(data + 28);
	    if (packetOffset != 0) return ret;
	    
	    try
	    {
		    PacketsFromFrame((byte*) *(nint*)(data + 16));
	    }
	    catch (Exception e)
	    {
            Plugin.Log.Error(e, "[PacketsFromFrame] Error!");
	    }

        return ret;
    }
    
    private void PacketsFromFrame(byte* framePtr)
    {
        if ((nuint)framePtr == 0)
        {
            Plugin.Log.Error("null ptr");
            return;
        }
        
        var headerSize = Unsafe.SizeOf<FrameHeader>();
        var headerSpan = new Span<byte>(framePtr, headerSize);
        var header = headerSpan.Cast<byte, FrameHeader>();
        var span = new Span<byte>(framePtr, (int)header.TotalSize);
        var data = span.Slice(headerSize, (int)header.TotalSize - headerSize);
        
        // Compression
        if (header.Compression != CompressionType.None)
        {
            SendNotification($"A frame was compressed.");
            return;
        }
        
        GameServerTime.SetLastServerTimestamp(header.TimeValue);
        
        // Deobfuscation
        var offset = 0;
        for (var i = 0; i < header.Count; i++)
        {
	        var pktHdrSize = Unsafe.SizeOf<PacketElementHeader>();
            var pktHdrSlice = data.Slice(offset, pktHdrSize);
            var pktHdr = pktHdrSlice.Cast<byte, PacketElementHeader>();
            var pktData = data.Slice(offset + pktHdrSize, (int)pktHdr.Size - pktHdrSize);
            var pktOpcode = OpcodeUtility.GetOpcodeFromPacketAtIpcStart(pktData);
            var needsDeobfuscation = versionConstants.ObfuscatedOpcodes.ContainsValue(pktOpcode);
            
            buffer.Clear();
            buffer.Write(pktHdrSlice);

            if (needsDeobfuscation)
            {
                UpdateKeys();
                var pos = buffer.Size;
                buffer.Write(pktData);
                var slice = buffer.Get(pos, pktData.Length);
                unscrambler.Unscramble(slice, keys[0], keys[1], keys[2], opcodeKeyTable);
            }
            else
            {
                buffer.Write(pktData);    
            }
            
            EnqueueToMachina(buffer.GetBuffer());
            
            offset += (int)pktHdr.Size;
        }
    }

    private static void EnqueueToMachina(ReadOnlySpan<byte> data)
    {
        var queue = Machina.FFXIV.Dalamud.DalamudClient.MessageQueue;
        queue?.Enqueue((GameServerTime.LastSeverTimestamp, data.ToArray()));
    }
    
    private static string GetRunningGameVersion()
    {
        var path = Environment.ProcessPath!;
        var parent = Directory.GetParent(path)!.FullName;
        var ffxivVerFile = Path.Combine(parent, "ffxivgame.ver");
        return File.Exists(ffxivVerFile) ? File.ReadAllText(ffxivVerFile) : "0000.00.00.0000.0000";
    }
    
    public static VersionConstants GetFallbackVersionConstant(uint opcodeKeyTableOffset, int opcodeKeyTableSize)
    {
        var opcodes = Machina.FFXIV.Headers.Opcodes.OpcodeManager.Instance.CurrentOpcodes;
        return new VersionConstants
        {
            GameVersion = GetRunningGameVersion(),
            InitZoneOpcode = 0x0,
            UnknownObfuscationInitOpcode = 0x0,
            OpcodeKeyTableOffset = opcodeKeyTableOffset,
            OpcodeKeyTableSize = opcodeKeyTableSize,
            ObfuscatedOpcodes = new Dictionary<string, int>
            {
                { "PlayerSpawn", opcodes["PlayerSpawn"] },
                { "NpcSpawn", opcodes["NpcSpawn"] },
                { "NpcSpawn2", opcodes["NpcSpawn2"] },

                { "ActionEffect01", opcodes["Ability1"] },
                { "ActionEffect08", opcodes["Ability8"] },
                { "ActionEffect16", opcodes["Ability16"] },
                { "ActionEffect24", opcodes["Ability24"] },
                { "ActionEffect32", opcodes["Ability32"] },

                { "StatusEffectList", opcodes["StatusEffectList"] },
                { "StatusEffectList3", opcodes["StatusEffectList3"] },

                { "Examine", 0x0 },
                { "UpdateGearset", 0x0 },
                { "UpdateParty", 0x0 },
                { "ActorControl", opcodes["ActorControl"] },
                { "ActorCast", opcodes["ActorCast"] },

                { "UnknownEffect01", 0x0 },
                { "UnknownEffect16", 0x0 },
                { "ActionEffect02", 0x0 },
                { "ActionEffect04", 0x0 }
            }
        };
    }
}
