using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using static TigerACT.Overlay.PictoActEntityResolver;
using static TigerACT.Overlay.PictoActTransforms;

namespace TigerACT.Overlay;

internal sealed class PictoActOverlayService : IDisposable
{
    private readonly PictoActScreenRenderer screenRenderer;
    private readonly IObjectTable? objectTable;
    private readonly IPluginLog? log;
    private readonly PictoActNativeVfxBackend? nativeVfx;
    private readonly object syncRoot = new();
    private readonly Dictionary<string, StoredPictoActShape> shapes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PictoActOverlayCommand> pendingCommands = [];
    private readonly List<nint> pendingNativeRemovals = [];
    private long clearGeneration;
    private long shapeSequence;
    private DateTimeOffset nextDynamicRefreshAt;

    internal PictoActOverlayService(
        IGameGui gameGui,
        ISigScanner? sigScanner = null,
        IGameInteropProvider? gameInteropProvider = null,
        IPluginLog? log = null,
        IObjectTable? objectTable = null)
    {
        screenRenderer = new PictoActScreenRenderer(gameGui);
        this.log = log;
        this.objectTable = objectTable;
        if (sigScanner is not null && gameInteropProvider is not null && log is not null)
        {
            nativeVfx = PictoActNativeVfxBackend.TryCreate(
                sigScanner,
                gameInteropProvider,
                log);
        }
    }

    internal int ShapeCount
    {
        get
        {
            lock (syncRoot)
            {
                return shapes.Count;
            }
        }
    }

    internal void Apply(string payload)
    {
        var generation = Volatile.Read(ref clearGeneration);
        IReadOnlyList<PictoActEntity>? entities = null;
        // Capture the object table at most once per payload, and only when a command
        // references an entity, so all selectors in one transaction rank the same frame.
        var commands = PictoActCommandParser.Parse(
            payload,
            value => ResolveEntityState(value, entities ??= CaptureEntities())?.Position);
        lock (syncRoot)
        {
            if (generation != clearGeneration)
            {
                return;
            }

            // One PictoACT payload is a drawing transaction. Keeping the whole batch under
            // one lock prevents a zone/auth clear from leaving only part of an 8-circle set.
            foreach (var command in commands)
            {
                if (command.ExecuteAt > DateTimeOffset.UtcNow)
                {
                    pendingCommands.Add(command);
                    continue;
                }

                ExecuteCommand(command, entities);
            }
        }
    }

    private void ExecuteCommand(PictoActOverlayCommand command, IReadOnlyList<PictoActEntity>? entities = null)
    {
        if (command.Remove)
        {
            if (command.RemovalScope == PictoActRemovalScope.Actor)
            {
                // Actor VFX live in Triggernometry's upstream manager in the Host. The
                // rewritten callback forwards that half there and brokers only static VFX.
                return;
            }

            CancelPendingMatching(command.Tag, command.Regex);
            RemoveMatching(command.Tag, command.Regex);
            return;
        }

        if (command.Change)
        {
            ChangeMatching(command);
            return;
        }

        var semanticTag = string.IsNullOrWhiteSpace(command.Tag)
            ? "Auto"
            : command.Tag;
        // PictoACT tags are selectors, not unique identifiers: several VFX with
        // one tag must coexist so a later Change/Remove can update the whole group.
        var storageKey = $"Shape:{Interlocked.Increment(ref shapeSequence)}";
        var shape = RefreshDynamicShape(command.Shape!,
            value => ResolveEntityState(value, entities ??= CaptureEntities())?.Position,
            value => ResolveEntityState(value, entities ??= CaptureEntities())?.Heading);
        shapes[storageKey] = new StoredPictoActShape(semanticTag, shape);
    }

    private void CancelPendingMatching(string? tag, Regex? regex)
    {
        pendingCommands.RemoveAll(command => MatchesSelector(
            string.IsNullOrWhiteSpace(command.Tag) ? "Auto" : command.Tag,
            tag,
            regex));
    }

    private static bool MatchesSelector(string semanticTag, string? tag, Regex? regex)
        => !string.IsNullOrWhiteSpace(tag)
            ? string.Equals(semanticTag, tag, StringComparison.OrdinalIgnoreCase)
            : regex is null || regex.IsMatch(semanticTag);

    private void RemoveMatching(string? tag, Regex? regex)
    {
        if (string.IsNullOrWhiteSpace(tag) && regex is null)
        {
            foreach (var stored in shapes.Values)
            {
                QueueNativeRemovals(stored.NativeHandles);
            }

            shapes.Clear();
            return;
        }

        foreach (var key in MatchingKeys(tag, regex))
        {
            QueueNativeRemovals(shapes[key].NativeHandles);
            shapes.Remove(key);
        }
    }

    private void ChangeMatching(PictoActOverlayCommand command)
    {
        foreach (var key in MatchingKeys(command.Tag, command.Regex))
        {
            var stored = shapes[key];
            stored.Shape = ApplyPatch(stored.Shape, command.Patch!);
            // A Change can replace the failed entity binding with fixed coordinates;
            // that shape will no longer visit RefreshDynamicShapes to recover itself.
            stored.DynamicRefreshFailed &= stored.Shape.RequiresDynamicRefresh;
            stored.NativeCreationFailed = false;
            stored.NativeShapes = null;
            stored.NativeDirty = stored.NativeHandles.Count > 0;
        }
    }

    internal IReadOnlyList<PictoActShape> ShapeSnapshot
    {
        get
        {
            lock (syncRoot)
            {
                return shapes.Values.Select(value => value.Shape).ToArray();
            }
        }
    }

    internal void Clear()
    {
        lock (syncRoot)
        {
            Interlocked.Increment(ref clearGeneration);
            ClearLocked();
            // Zone notifications can arrive on the parser thread. Draw drains these handles
            // on Dalamud's framework thread, where calling the client VFX remover is safe.
        }
    }

    private void ClearLocked()
    {
        foreach (var stored in shapes.Values)
        {
            QueueNativeRemovals(stored.NativeHandles);
        }

        shapes.Clear();
        // A delayed create from the previous territory must not resurrect stale VFX later.
        pendingCommands.Clear();
    }

    private string[] MatchingKeys(string? tag, Regex? regex)
        => shapes
            .Where(pair => MatchesSelector(pair.Value.SemanticTag, tag, regex))
            .Select(pair => pair.Key)
            .ToArray();

    internal void Draw()
    {
        List<PictoActShape>? fallbackShapes = null;
        lock (syncRoot)
        {
            if (shapes.Count == 0 && pendingCommands.Count == 0 && pendingNativeRemovals.Count == 0)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            if (pendingCommands.Count > 0)
            {
                ProcessPending(now);
            }
            DrainNativeRemovals();
            if (shapes.Count > 0)
            {
                List<string>? expiredKeys = null;
                foreach (var pair in shapes)
                {
                    if (pair.Value.Shape.ExpiresAt <= now)
                    {
                        (expiredKeys ??= []).Add(pair.Key);
                    }
                }
                if (expiredKeys is not null)
                {
                    foreach (var expired in expiredKeys)
                    {
                        QueueNativeRemovals(shapes[expired].NativeHandles);
                        shapes.Remove(expired);
                    }
                }

                // Expired drawings must not resolve vanished or invalid entities before
                // cleanup: a failing refresh used to prevent its own expiry indefinitely.
                if (shapes.Count > 0 && now >= nextDynamicRefreshAt)
                {
                    RefreshDynamicShapes();
                    // Upstream PictoACT samples moving entities at roughly 100 ms.
                    nextDynamicRefreshAt = now.AddMilliseconds(100);
                }
            }

            DrainNativeRemovals();
            foreach (var stored in shapes.Values)
            {
                if (stored.DynamicRefreshFailed || stored.Shape.StartsAt > now)
                {
                    continue;
                }
                ActivateOrUpdateNative(stored);
                if (ShouldDrawScreenFallback(
                        stored.Shape.Kind,
                        nativeVfx is not null))
                {
                    (fallbackShapes ??= []).Add(stored.Shape);
                }
            }
        }

        if (fallbackShapes is null || fallbackShapes.Count == 0)
        {
            return;
        }

        var drawList = ImGui.GetBackgroundDrawList();
        foreach (var shape in fallbackShapes)
        {
            screenRenderer.DrawWorldShape(drawList, shape);
        }
    }

    public void Dispose()
    {
        lock (syncRoot)
        {
            ClearLocked();
            DrainNativeRemovals();
            nativeVfx?.Dispose();
        }
    }

    internal void ProcessPending(DateTimeOffset now)
    {
        lock (syncRoot)
        {
            if (pendingCommands.Count == 0)
            {
                return;
            }

            var due = pendingCommands
                .Where(command => command.ExecuteAt <= now)
                .OrderBy(command => command.ExecuteAt)
                .ToArray();
            foreach (var command in due)
            {
                if (!pendingCommands.Remove(command))
                {
                    // A due Remove can cancel another command from the same snapshot.
                    continue;
                }

                ExecuteCommand(command);
            }
        }
    }

    private void ActivateOrUpdateNative(StoredPictoActShape stored)
    {
        if (nativeVfx is null || stored.NativeCreationFailed)
        {
            return;
        }

        try
        {
            // Polygon decomposition is deterministic for one shape revision but can be
            // expensive for large BBY safe-zone paths, so only rebuild it after Change.
            var nativeShapes = stored.NativeShapes ??= PictoActGeometry.BuildNativeShapes(stored.Shape);
            while (stored.NativeHandles.Count > nativeShapes.Count)
            {
                var lastIndex = stored.NativeHandles.Count - 1;
                QueueNativeRemoval(stored.NativeHandles[lastIndex]);
                stored.NativeHandles.RemoveAt(lastIndex);
            }

            for (var index = 0; index < nativeShapes.Count; index++)
            {
                if (index == stored.NativeHandles.Count)
                {
                    stored.NativeHandles.Add(nint.Zero);
                }

                var handle = stored.NativeHandles[index];
                if (handle != nint.Zero && !nativeVfx.IsActive(handle))
                {
                    // The client can independently reclaim one member of a compound polygon.
                    // Recreate only that member and keep the remaining native VFX stable.
                    handle = nint.Zero;
                    stored.NativeHandles[index] = nint.Zero;
                }

                if (handle == nint.Zero)
                {
                    stored.NativeHandles[index] = nativeVfx.Create(nativeShapes[index]);
                    continue;
                }

                if (stored.NativeDirty && !nativeVfx.Update(handle, nativeShapes[index]))
                {
                    // The remove hook can run between IsActive and Update. Clear() owns
                    // territory invalidation, so a still-stored shape is safe to recreate.
                    stored.NativeHandles[index] = nativeVfx.Create(nativeShapes[index]);
                }
            }

            stored.NativeDirty = false;
        }
        catch (Exception ex)
        {
            QueueNativeRemovals(stored.NativeHandles);
            stored.NativeHandles.Clear();
            stored.NativeCreationFailed = true;
            log?.Warning(ex, $"PictoACT native VFX '{stored.Shape.VfxPath}' failed.");
        }
    }

    private void RefreshDynamicShapes()
    {
        if (objectTable is null)
        {
            return;
        }

        IReadOnlyList<PictoActEntity>? entities = null;
        foreach (var stored in shapes.Values.Where(value => value.Shape.RequiresDynamicRefresh))
        {
            PictoActShape refreshed;
            try
            {
                refreshed = RefreshDynamicShape(
                    stored.Shape,
                    value => ResolveEntityState(value, entities ??= CaptureEntities())?.Position,
                    value => ResolveEntityState(value, entities ??= CaptureEntities())?.Heading);
            }
            catch (InvalidDataException ex)
            {
                // Entity movement can invalidate an initially valid _d expression.
                // Hide only that drawing, retry at the normal cadence, and avoid
                // showing a stale safe spot or poisoning every other shape's update.
                QueueNativeRemovals(stored.NativeHandles);
                stored.NativeHandles.Clear();
                if (!stored.DynamicRefreshFailed)
                    log?.Warning(ex, "PictoACT dynamic drawing {Tag} suspended until its entity parameters are valid.", stored.SemanticTag);
                stored.DynamicRefreshFailed = true;
                continue;
            }

            stored.DynamicRefreshFailed = false;
            var renderStateChanged = !HasEquivalentRenderState(stored.Shape, refreshed);
            stored.Shape = refreshed;
            if (!renderStateChanged)
            {
                continue;
            }

            stored.NativeShapes = null;
            stored.NativeDirty = stored.NativeHandles.Count > 0;
        }
    }

    internal static bool ShouldDrawScreenFallback(
        PictoActShapeKind kind,
        bool nativeBackendAvailable)
    {
        if (kind == PictoActShapeKind.NativeOnly)
        {
            return false;
        }

        // A native-capable omen with no handle must not silently become a screen overlay:
        // ImGui has no access to the game's depth buffer and will draw the range over actors.
        return !nativeBackendAvailable;
    }

    private void QueueNativeRemovals(IEnumerable<nint> handles)
    {
        foreach (var handle in handles)
        {
            QueueNativeRemoval(handle);
        }
    }

    private void QueueNativeRemoval(nint handle)
    {
        if (handle != nint.Zero)
        {
            pendingNativeRemovals.Add(handle);
        }
    }

    private void DrainNativeRemovals()
    {
        if (nativeVfx is null || pendingNativeRemovals.Count == 0)
        {
            pendingNativeRemovals.Clear();
            return;
        }

        foreach (var handle in pendingNativeRemovals)
        {
            try
            {
                _ = nativeVfx.Remove(handle);
            }
            catch (Exception ex)
            {
                log?.Warning(ex, $"PictoACT native VFX 0x{handle:X} could not be removed.");
            }
        }

        pendingNativeRemovals.Clear();
    }

    private IReadOnlyList<PictoActEntity> CaptureEntities()
    {
        if (objectTable is null)
        {
            return [];
        }

        var result = new List<PictoActEntity>();
        foreach (var gameObject in objectTable)
        {
            var character = gameObject as ICharacter;
            result.Add(new PictoActEntity(
                gameObject.EntityId,
                gameObject.Position,
                gameObject.Rotation,
                unchecked((byte)gameObject.ObjectKind),
                character?.ClassJob.RowId ?? 0,
                character?.CurrentHp ?? 0,
                gameObject.OwnerId,
                // Battle characters encode their target as a plain entity ID in the low
                // half, matching the TargetID that the Host exposes to Triggernometry.
                unchecked((uint)gameObject.TargetObjectId)));
        }

        return result;
    }
}
