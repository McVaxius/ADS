using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using ADS.Models;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using ECommons.GameHelpers;
using ECommons.Hooks;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace ADS.Services;

public sealed unsafe class HigherLowerVfxTraceService : IDisposable
{
    private const int MaxRows = 1000;
    private const int MaxPendingRows = 4096;
    private const int MaxTrackedEffects = 4096;
    private const int MaxEventsPerUpdate = 64;
    private const int BacklogLogThreshold = 128;
    private const int MaxPathChars = 512;
    private const float HigherLowerNearbyRadius = 80f;
    private static readonly TimeSpan BacklogLogInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TrackedEffectLifetime = TimeSpan.FromSeconds(30);

    private readonly IObjectTable objectTable;
    private readonly IClientState clientState;
    private readonly TreasureHighLowDiagnosticService diagnostics;
    private readonly IPluginLog log;
    private readonly object gate = new();
    private readonly Queue<RawVfxEvent> pending = new();
    private readonly List<VfxEventRow> rows = new();
    private readonly Dictionary<nint, KnownVfx> knownVfx = new();
    private volatile CaptureScope? captureScope;
    private HigherLowerCardVfxSolverService? cardSolver;
    private ulong rowSequence;
    private DateTime nextBacklogLogUtc = DateTime.MinValue;
    private DateTime nextTrackedPruneUtc;
    private int lastTrackedSnapshotCount;

    public HigherLowerVfxTraceService(
        IObjectTable objectTable,
        IClientState clientState,
        TreasureHighLowDiagnosticService diagnostics,
        IPluginLog log)
    {
        this.objectTable = objectTable;
        this.clientState = clientState;
        this.diagnostics = diagnostics;
        this.log = log;
    }

    public void AttachCardSolver(HigherLowerCardVfxSolverService solver)
        => cardSolver = solver;

    public int PendingCount
    {
        get
        {
            lock (gate)
                return pending.Count;
        }
    }

    public int LastTrackedSnapshotCount
        => lastTrackedSnapshotCount;

    public void SetCaptureScope(uint territoryId, bool enabled)
    {
        lock (gate)
        {
            var previous = captureScope;
            if (enabled ? previous?.TerritoryId == territoryId : previous == null)
                return;

            // A callback already in progress may only enqueue into the scope it started in.
            captureScope = enabled ? new CaptureScope(territoryId) : null;
            pending.Clear();
            pending.TrimExcess();
            knownVfx.Clear();
            knownVfx.TrimExcess();
            lastTrackedSnapshotCount = 0;

            if (previous == null)
            {
                ActorVfx.ActorVfxCreateEvent += OnActorVfxCreate;
                ActorVfx.ActorVfxDtorEvent += OnActorVfxDtor;
                StaticVfx.StaticVfxCreateEvent += OnStaticVfxCreate;
                StaticVfx.StaticVfxRunEvent += OnStaticVfxRun;
                StaticVfx.StaticVfxDtorEvent += OnStaticVfxDtor;
            }
            else if (!enabled)
            {
                ActorVfx.ActorVfxCreateEvent -= OnActorVfxCreate;
                ActorVfx.ActorVfxDtorEvent -= OnActorVfxDtor;
                StaticVfx.StaticVfxCreateEvent -= OnStaticVfxCreate;
                StaticVfx.StaticVfxRunEvent -= OnStaticVfxRun;
                StaticVfx.StaticVfxDtorEvent -= OnStaticVfxDtor;
            }
        }
    }

    public IReadOnlyList<VfxEventRow> GetRowsSnapshot()
    {
        lock (gate)
            return rows.ToList();
    }

    public IReadOnlyList<TrackedVfxRow> GetTrackedSnapshot(DutyContextSnapshot context)
    {
        var now = DateTime.UtcNow;
        List<KeyValuePair<nint, KnownVfx>> tracked;
        lock (gate)
        {
            if (knownVfx.Count == 0)
            {
                lastTrackedSnapshotCount = 0;
                return [];
            }

            PruneTrackedEffects(now);
            tracked = knownVfx.ToList();
        }

        var result = new List<TrackedVfxRow>(tracked.Count);
        foreach (var (pointer, effect) in tracked)
        {
            var path = effect.Path;
            var caster = ResolveObject(effect.CasterId);
            var target = ResolveObject(effect.TargetId);
            var distance = GetDistance(effect.Position);
            var relevant = IsHigherLowerRelevant(
                effect.IsStatic,
                path,
                caster,
                target,
                context,
                distance);
            var cardProbe = cardSolver?.FindTrackedProbe(path, (long)pointer, effect.Position);
            if (cardProbe == null && IsKnownCardVfxPath(path))
                cardProbe = cardSolver?.BuildProbe(path, pointer, effect.Position, now, context);
            var cardFields = BuildTrackedCardFields(path, cardProbe);

            result.Add(new TrackedVfxRow(
                Path: path,
                VfxId: (long)pointer,
                CasterId: effect.CasterId,
                TargetId: effect.TargetId,
                CasterLabel: BuildObjectLabel(effect.CasterId, caster),
                TargetLabel: BuildObjectLabel(effect.TargetId, target),
                TerritoryId: context.TerritoryTypeId != 0 ? context.TerritoryTypeId : clientState.TerritoryType,
                MapId: context.MapId,
                Position: effect.Position,
                Scale: effect.Scale,
                Rotation: effect.Rotation,
                Distance: distance,
                AgeSeconds: (float)Math.Max(0, (now - effect.LastSeenUtc).TotalSeconds),
                IsStatic: effect.IsStatic,
                HasRun: effect.HasRun,
                HigherLowerRelevant: relevant,
                CardSource: cardFields.CardSource,
                Slot: cardFields.Slot,
                TextureIndex: cardFields.TextureIndex,
                DecodedCard: cardFields.DecodedCard,
                SolverReason: cardFields.SolverReason));
        }

        var ordered = result
            .OrderByDescending(static x => x.HigherLowerRelevant)
            .ThenBy(static x => x.AgeSeconds)
            .ThenBy(static x => x.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        lastTrackedSnapshotCount = ordered.Count;
        return ordered;
    }

    public void Clear()
    {
        lock (gate)
        {
            rows.Clear();
            pending.Clear();
        }
    }

    public void Update(DutyContextSnapshot context, bool allowProcessing, bool explorerOpen)
    {
        List<RawVfxEvent> drained;
        var pendingBefore = 0;
        var pendingAfter = 0;
        lock (gate)
        {
            if (knownVfx.Count > 0)
            {
                var now = DateTime.UtcNow;
                if (now >= nextTrackedPruneUtc)
                {
                    PruneTrackedEffects(now);
                    nextTrackedPruneUtc = now.AddSeconds(1);
                }
            }

            if (pending.Count == 0)
                return;

            pendingBefore = pending.Count;
            if (!allowProcessing && !explorerOpen)
            {
                pending.Clear();
                LogBacklogIfNeeded(context, pendingBefore, processed: 0, remaining: 0, dropped: pendingBefore, "idle-drop");
                return;
            }

            var takeCount = Math.Min(pending.Count, MaxEventsPerUpdate);
            drained = new List<RawVfxEvent>(takeCount);
            for (var i = 0; i < takeCount; i++)
                drained.Add(pending.Dequeue());
            pendingAfter = pending.Count;
        }

        LogBacklogIfNeeded(context, pendingBefore, drained.Count, pendingAfter, dropped: 0, "process");

        foreach (var raw in drained)
        {
            var (row, probe) = BuildRow(raw, context);
            lock (gate)
            {
                rows.Add(row);
                while (rows.Count > MaxRows)
                    rows.RemoveAt(0);
            }

            if (allowProcessing)
            {
                diagnostics.RecordVfxEvent(row);
                if (probe != null)
                    cardSolver?.RecordProbe(probe);
            }
        }
    }

    private void LogBacklogIfNeeded(DutyContextSnapshot context, int pendingBefore, int processed, int remaining, int dropped, string reason)
    {
        if (pendingBefore < BacklogLogThreshold
            && remaining < BacklogLogThreshold
            && dropped < BacklogLogThreshold)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (now < nextBacklogLogUtc)
            return;

        nextBacklogLogUtc = now + BacklogLogInterval;
        log.Debug(
            $"[ADS][VFX] Higher/Lower VFX backlog reason={reason}; pendingBefore={pendingBefore}; processed={processed}; remaining={remaining}; dropped={dropped}; tracked={lastTrackedSnapshotCount}; territory={context.TerritoryTypeId}; map={context.MapId}.");
    }

    public void Dispose()
        => SetCaptureScope(0, enabled: false);

    private void OnActorVfxCreate(nint vfxPtr, nint vfxPathPtr, nint casterAddress, nint targetAddress, float a4, byte a5, ushort a6, byte a7)
    {
        if (captureScope is not { } scope || vfxPtr == nint.Zero)
            return;

        try
        {
            var snapshot = ReadVfxSnapshot(vfxPtr);
            var raw = new RawVfxEvent(
                VfxEventKind.ActorCreate,
                vfxPtr,
                ReadPath(vfxPathPtr),
                ResolveActorId(snapshot.ActorCasterId, casterAddress),
                ResolveActorId(snapshot.ActorTargetId, targetAddress),
                snapshot.Position,
                snapshot.Scale,
                snapshot.Rotation,
                IsStatic: false,
                HasRun: true,
                CasterAddress: casterAddress,
                TargetAddress: targetAddress,
                FloatArgument: a4,
                ActorA5: a5,
                ActorA6: a6,
                ActorA7: a7);
            Enqueue(scope, raw);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ADS][VFX] Actor VFX create callback failed.");
        }
    }

    private void OnActorVfxDtor(nint actorVfxAddress)
    {
        if (captureScope is not { } scope || actorVfxAddress == nint.Zero)
            return;

        try
        {
            var snapshot = ReadVfxSnapshot(actorVfxAddress);
            var raw = new RawVfxEvent(
                VfxEventKind.ActorDtor,
                actorVfxAddress,
                string.Empty,
                snapshot.ActorCasterId,
                snapshot.ActorTargetId,
                snapshot.Position,
                snapshot.Scale,
                snapshot.Rotation,
                IsStatic: false,
                HasRun: true);
            Enqueue(scope, raw);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ADS][VFX] Actor VFX dtor callback failed.");
        }
    }

    private void OnStaticVfxCreate(nint vfxPtr, string path, string systemSource)
    {
        if (captureScope is not { } scope || vfxPtr == nint.Zero)
            return;

        try
        {
            var snapshot = ReadVfxSnapshot(vfxPtr);
            var raw = new RawVfxEvent(
                VfxEventKind.StaticCreate,
                vfxPtr,
                path ?? string.Empty,
                snapshot.StaticCasterId,
                snapshot.StaticTargetId,
                snapshot.Position,
                snapshot.Scale,
                snapshot.Rotation,
                IsStatic: true,
                HasRun: false,
                StaticSystemSource: systemSource);
            Enqueue(scope, raw);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ADS][VFX] Static VFX create callback failed.");
        }
    }

    private void OnStaticVfxRun(nint staticVfxAddress, float a1, uint a2)
    {
        if (captureScope is not { } scope || staticVfxAddress == nint.Zero)
            return;

        try
        {
            var snapshot = ReadVfxSnapshot(staticVfxAddress);
            var raw = new RawVfxEvent(
                VfxEventKind.StaticRun,
                staticVfxAddress,
                string.Empty,
                snapshot.StaticCasterId,
                snapshot.StaticTargetId,
                snapshot.Position,
                snapshot.Scale,
                snapshot.Rotation,
                IsStatic: true,
                HasRun: true,
                FloatArgument: a1,
                StaticRunFlags: a2);
            Enqueue(scope, raw);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ADS][VFX] Static VFX run callback failed.");
        }
    }

    private void OnStaticVfxDtor(nint staticVfxAddress)
    {
        if (captureScope is not { } scope || staticVfxAddress == nint.Zero)
            return;

        try
        {
            var snapshot = ReadVfxSnapshot(staticVfxAddress);
            var raw = new RawVfxEvent(
                VfxEventKind.StaticDtor,
                staticVfxAddress,
                string.Empty,
                snapshot.StaticCasterId,
                snapshot.StaticTargetId,
                snapshot.Position,
                snapshot.Scale,
                snapshot.Rotation,
                IsStatic: true,
                HasRun: true);
            Enqueue(scope, raw);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "[ADS][VFX] Static VFX dtor callback failed.");
        }
    }

    private void Enqueue(CaptureScope scope, RawVfxEvent raw)
    {
        lock (gate)
        {
            if (!ReferenceEquals(scope, captureScope))
                return;

            var isCreate = raw.Kind is VfxEventKind.ActorCreate or VfxEventKind.StaticCreate;
            if (!isCreate && knownVfx.TryGetValue(raw.Pointer, out var known))
                raw = raw with
                {
                    Path = string.IsNullOrWhiteSpace(raw.Path) ? known.Path : raw.Path,
                    CasterId = raw.CasterId is 0 or ulong.MaxValue ? known.CasterId : raw.CasterId,
                    TargetId = raw.TargetId is 0 or ulong.MaxValue ? known.TargetId : raw.TargetId,
                    Position = raw.Position == Vector3.Zero ? known.Position : raw.Position,
                    Scale = raw.Scale == Vector3.Zero ? known.Scale : raw.Scale,
                    Rotation = raw.Rotation.IsZero ? known.Rotation : raw.Rotation,
                };

            pending.Enqueue(raw);
            while (pending.Count > MaxPendingRows)
                pending.Dequeue();

            if (raw.Kind is VfxEventKind.ActorDtor or VfxEventKind.StaticDtor)
            {
                knownVfx.Remove(raw.Pointer);
                return;
            }

            if (knownVfx.Count >= MaxTrackedEffects && !knownVfx.ContainsKey(raw.Pointer))
            {
                PruneTrackedEffects(raw.TimestampUtc);
                if (knownVfx.Count >= MaxTrackedEffects)
                    return;
            }

            knownVfx[raw.Pointer] = new KnownVfx(
                raw.Path,
                raw.CasterId,
                raw.TargetId,
                raw.IsStatic,
                raw.Position,
                raw.Scale,
                raw.Rotation,
                raw.HasRun,
                raw.TimestampUtc);
        }
    }

    private void PruneTrackedEffects(DateTime now)
    {
        foreach (var (pointer, effect) in knownVfx)
        {
            if (now - effect.LastSeenUtc >= TrackedEffectLifetime)
                knownVfx.Remove(pointer);
        }
    }

    private (VfxEventRow Row, HigherLowerCardVfxSolverService.CardProbeRow? Probe) BuildRow(RawVfxEvent raw, DutyContextSnapshot context)
    {
        var caster = ResolveObject(raw.CasterId);
        var target = ResolveObject(raw.TargetId);
        var distance = GetDistance(raw.Position);
        var relevant = IsHigherLowerRelevant(raw.IsStatic, raw.Path, caster, target, context, distance);
        var probe = cardSolver?.BuildProbe(raw.Path, raw.Pointer, raw.Position, raw.TimestampUtc, context);

        var row = new VfxEventRow(
            Sequence: ++rowSequence,
            TimestampUtc: raw.TimestampUtc,
            Kind: raw.Kind,
            Path: raw.Path,
            Pointer: raw.Pointer,
            CasterId: raw.CasterId,
            TargetId: raw.TargetId,
            CasterLabel: BuildObjectLabel(raw.CasterId, caster),
            TargetLabel: BuildObjectLabel(raw.TargetId, target),
            CasterName: caster?.Name ?? string.Empty,
            TargetName: target?.Name ?? string.Empty,
            CasterBaseId: caster?.BaseId ?? 0,
            TargetBaseId: target?.BaseId ?? 0,
            TerritoryId: context.TerritoryTypeId != 0 ? context.TerritoryTypeId : clientState.TerritoryType,
            MapId: context.MapId,
            Position: raw.Position,
            Scale: raw.Scale,
            Rotation: raw.Rotation,
            Distance: distance,
            IsStatic: raw.IsStatic,
            HasRun: raw.HasRun,
            HigherLowerRelevant: relevant,
            SourceParams: raw.FormatSourceParams(),
            CardSource: probe?.CardSource ?? string.Empty,
            Slot: probe?.Slot ?? string.Empty,
            TextureIndex: probe?.TextureIndex,
            DecodedCard: probe?.DecodedCard,
            SolverReason: probe?.Reason ?? string.Empty);

        return (row, probe);
    }

    private static CardFields BuildTrackedCardFields(string path, HigherLowerCardVfxSolverService.CardProbeRow? probe)
    {
        if (probe != null)
        {
            return new CardFields(
                probe.CardSource,
                probe.Slot,
                probe.TextureIndex,
                probe.DecodedCard,
                probe.Reason);
        }

        var normalizedPath = HigherLowerCardVfxCatalog.NormalizePath(path);
        if (HigherLowerCardVfxCatalog.IsEffectOnly(normalizedPath))
            return new CardFields(HigherLowerCardVfxSolverService.AvfxTexturePathSource, "unknown", null, null, "effect-only-card-vfx");

        if (HigherLowerCardVfxCatalog.TryGetCatalog(normalizedPath, out _))
            return new CardFields(HigherLowerCardVfxSolverService.AvfxTexturePathSource, "unknown", null, null, "no-card-texture-path");

        return CardFields.Empty;
    }

    private static bool IsKnownCardVfxPath(string path)
    {
        var normalizedPath = HigherLowerCardVfxCatalog.NormalizePath(path);
        return HigherLowerCardVfxCatalog.IsEffectOnly(normalizedPath)
               || HigherLowerCardVfxCatalog.TryGetCatalog(normalizedPath, out _);
    }

    private ObjectInfo? ResolveObject(ulong objectId)
    {
        if (objectId is 0 or ulong.MaxValue)
            return null;

        var localPosition = objectTable.LocalPlayer?.Position;
        foreach (var obj in objectTable)
        {
            if (obj == null)
                continue;

            if (obj.GameObjectId != objectId
                && obj.EntityId != objectId
                && (uint)obj.GameObjectId != (uint)objectId)
            {
                continue;
            }

            var native = (GameObject*)obj.Address;
            var layoutId = native == null ? 0u : native->LayoutId;
            var gimmickId = native == null ? 0u : native->GimmickId;
            var eventState = native == null ? 0 : native->EventState;
            var eventId = native == null ? 0u : native->EventId.Id;
            var distance = localPosition.HasValue
                ? Vector3.Distance(localPosition.Value, obj.Position)
                : (float?)null;

            return new ObjectInfo(
                Name: obj.Name.TextValue.Trim(),
                ObjectKind: obj.ObjectKind,
                GameObjectId: obj.GameObjectId,
                EntityId: obj.EntityId,
                BaseId: obj.BaseId,
                LayoutId: layoutId,
                GimmickId: gimmickId,
                EventState: eventState,
                EventId: eventId,
                Targetable: obj.IsTargetable,
                Position: obj.Position,
                Distance: distance);
        }

        return null;
    }

    private ulong ResolveActorId(ulong snapshotId, nint address)
    {
        if (snapshotId is not (0 or ulong.MaxValue) || address == nint.Zero)
            return snapshotId;

        foreach (var obj in objectTable)
        {
            if (obj?.Address == address)
                return obj.GameObjectId;
        }

        return snapshotId;
    }

    private float? GetDistance(Vector3 position)
    {
        if (objectTable.LocalPlayer == null || position == Vector3.Zero)
            return null;

        return Vector3.Distance(objectTable.LocalPlayer.Position, position);
    }

    private static bool IsHigherLowerRelevant(
        bool isStatic,
        string path,
        ObjectInfo? caster,
        ObjectInfo? target,
        DutyContextSnapshot context,
        float? distance)
    {
        if (IsHigherLowerObject(caster) || IsHigherLowerObject(target))
            return true;

        if (!TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId))
            return false;

        if (isStatic && distance is { } staticDistance && staticDistance <= HigherLowerNearbyRadius)
            return true;

        return ContainsAny(path, "high", "low", "card", "treasure", "lure");
    }

    private static bool IsHigherLowerObject(ObjectInfo? info)
    {
        if (info == null)
            return false;

        if (info.BaseId == 2007457 || IsHighLowName(info.Name))
            return true;

        return info.Distance is { } distance
               && distance <= HigherLowerNearbyRadius
               && info.ObjectKind == ObjectKind.EventObj
               && (string.IsNullOrWhiteSpace(info.Name)
                   || ContainsAny(info.Name, "High", "Low", "card", "lure", "lock", "treasure"));
    }

    private static bool IsHighLowName(string name)
        => string.Equals(name, "High", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Low", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string value, params string[] needles)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildObjectLabel(ulong id, ObjectInfo? info)
    {
        if (id == 0)
            return "-";

        if (info == null)
            return $"0x{id:X}";

        return string.IsNullOrWhiteSpace(info.Name)
            ? $"0x{id:X} base={info.BaseId}"
            : $"{info.Name} (0x{id:X}, base={info.BaseId})";
    }

    private static VfxStructSnapshot ReadVfxSnapshot(nint vfxPtr)
    {
        if (vfxPtr == nint.Zero)
            return VfxStructSnapshot.Empty;

        var vfx = (VfxStruct*)vfxPtr;
        return new VfxStructSnapshot(
            Position: vfx->Position,
            Scale: vfx->Scale,
            Rotation: new VfxRotation(vfx->Rotation.X, vfx->Rotation.Y, vfx->Rotation.Z, vfx->Rotation.W),
            ActorCasterId: vfx->ActorCasterID,
            ActorTargetId: vfx->ActorTargetID,
            StaticCasterId: vfx->StaticCasterID,
            StaticTargetId: vfx->StaticTargetID);
    }

    private static string ReadPath(nint pathPtr)
    {
        if (pathPtr == nint.Zero)
            return string.Empty;

        var value = Marshal.PtrToStringAnsi(pathPtr) ?? string.Empty;
        value = value.TrimEnd('\0');
        return value.Length <= MaxPathChars ? value : value[..MaxPathChars];
    }

    private static string Format(Vector3 value)
        => string.Create(CultureInfo.InvariantCulture, $"{value.X:0.00},{value.Y:0.00},{value.Z:0.00}");

    private static string FormatId(ulong value)
        => value == 0 ? "none" : $"0x{value:X}";

    private static string Escape(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);

    public enum VfxEventKind
    {
        ActorCreate,
        ActorDtor,
        StaticCreate,
        StaticRun,
        StaticDtor,
    }

    public readonly record struct VfxRotation(float X, float Y, float Z, float W)
    {
        public bool IsZero
            => X == 0f && Y == 0f && Z == 0f && W == 0f;

        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"{X:0.###},{Y:0.###},{Z:0.###},{W:0.###}");
    }

    public sealed record VfxEventRow(
        ulong Sequence,
        DateTime TimestampUtc,
        VfxEventKind Kind,
        string Path,
        nint Pointer,
        ulong CasterId,
        ulong TargetId,
        string CasterLabel,
        string TargetLabel,
        string CasterName,
        string TargetName,
        uint CasterBaseId,
        uint TargetBaseId,
        uint TerritoryId,
        uint MapId,
        Vector3 Position,
        Vector3 Scale,
        VfxRotation Rotation,
        float? Distance,
        bool IsStatic,
        bool HasRun,
        bool HigherLowerRelevant,
        string SourceParams,
        string CardSource,
        string Slot,
        int? TextureIndex,
        int? DecodedCard,
        string SolverReason)
    {
        public string KindLabel
            => Kind.ToString();

        public string PositionText
            => Position == Vector3.Zero ? "-" : Format(Position);

        public string DistanceText
            => Distance.HasValue ? Distance.Value.ToString("0.00", CultureInfo.InvariantCulture) : "-";

        public string ScaleRotationText
            => $"scale={Format(Scale)} rot={Rotation}";

        public string TextureIndexText
            => TextureIndex.HasValue ? TextureIndex.Value.ToString(CultureInfo.InvariantCulture) : "unknown";

        public string DecodedCardText
            => DecodedCard.HasValue ? DecodedCard.Value.ToString(CultureInfo.InvariantCulture) : "unknown";

        public string ToHldbgLogLine()
            => $"vfx kind={KindLabel} path='{Escape(Path)}' ptr=0x{Pointer:X} caster={FormatId(CasterId)} target={FormatId(TargetId)} " +
               $"casterBaseId={CasterBaseId} targetBaseId={TargetBaseId} pos={PositionText} distance={DistanceText} scale={Format(Scale)} rotation={Rotation} " +
               $"territory={TerritoryId} map={MapId} isStatic={IsStatic} hasRun={HasRun} sourceParams=\"{Escape(SourceParams)}\"";

        public bool MatchesText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return true;

            return KindLabel.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || Path.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || CasterLabel.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || TargetLabel.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || CasterName.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || TargetName.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || CardSource.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || Slot.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || SolverReason.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || SourceParams.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || TextureIndexText.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || DecodedCardText.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || Pointer.ToString("X", CultureInfo.InvariantCulture).Contains(text, StringComparison.OrdinalIgnoreCase)
                   || CasterId.ToString("X", CultureInfo.InvariantCulture).Contains(text, StringComparison.OrdinalIgnoreCase)
                   || TargetId.ToString("X", CultureInfo.InvariantCulture).Contains(text, StringComparison.OrdinalIgnoreCase)
                   || CasterBaseId.ToString(CultureInfo.InvariantCulture).Contains(text, StringComparison.OrdinalIgnoreCase)
                   || TargetBaseId.ToString(CultureInfo.InvariantCulture).Contains(text, StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed record TrackedVfxRow(
        string Path,
        long VfxId,
        ulong CasterId,
        ulong TargetId,
        string CasterLabel,
        string TargetLabel,
        uint TerritoryId,
        uint MapId,
        Vector3 Position,
        Vector3 Scale,
        VfxRotation Rotation,
        float? Distance,
        float AgeSeconds,
        bool IsStatic,
        bool HasRun,
        bool HigherLowerRelevant,
        string CardSource,
        string Slot,
        int? TextureIndex,
        int? DecodedCard,
        string SolverReason)
    {
        public string PositionText
            => Position == Vector3.Zero ? "-" : Format(Position);

        public string DistanceText
            => Distance.HasValue ? Distance.Value.ToString("0.00", CultureInfo.InvariantCulture) : "-";

        public string ScaleRotationText
            => $"scale={Format(Scale)} rot={Rotation}";

        public string TextureIndexText
            => TextureIndex.HasValue ? TextureIndex.Value.ToString(CultureInfo.InvariantCulture) : "unknown";

        public string DecodedCardText
            => DecodedCard.HasValue ? DecodedCard.Value.ToString(CultureInfo.InvariantCulture) : "unknown";
    }

    private readonly record struct CardFields(
        string CardSource,
        string Slot,
        int? TextureIndex,
        int? DecodedCard,
        string SolverReason)
    {
        public static CardFields Empty { get; } = new(string.Empty, string.Empty, null, null, string.Empty);
    }

    private readonly record struct RawVfxEvent(
        VfxEventKind Kind,
        nint Pointer,
        string Path,
        ulong CasterId,
        ulong TargetId,
        Vector3 Position,
        Vector3 Scale,
        VfxRotation Rotation,
        bool IsStatic,
        bool HasRun,
        nint CasterAddress = default,
        nint TargetAddress = default,
        float FloatArgument = 0,
        byte ActorA5 = 0,
        ushort ActorA6 = 0,
        byte ActorA7 = 0,
        uint StaticRunFlags = 0,
        string? StaticSystemSource = null)
    {
        public DateTime TimestampUtc { get; } = DateTime.UtcNow;

        public string FormatSourceParams()
        {
            return Kind switch
            {
                VfxEventKind.ActorCreate => string.Create(CultureInfo.InvariantCulture,
                    $"casterAddress=0x{CasterAddress:X} targetAddress=0x{TargetAddress:X} a4={FloatArgument:0.###} a5={ActorA5} a6={ActorA6} a7={ActorA7} actorCaster=0x{CasterId:X} actorTarget=0x{TargetId:X}"),
                VfxEventKind.ActorDtor => $"actorCaster=0x{CasterId:X} actorTarget=0x{TargetId:X}",
                VfxEventKind.StaticCreate => $"systemSource='{Escape(StaticSystemSource ?? string.Empty)}' staticCaster=0x{CasterId:X} staticTarget=0x{TargetId:X}",
                VfxEventKind.StaticRun => string.Create(CultureInfo.InvariantCulture,
                    $"a1={FloatArgument:0.###} a2=0x{StaticRunFlags:X8} staticCaster=0x{CasterId:X} staticTarget=0x{TargetId:X}"),
                VfxEventKind.StaticDtor => $"staticCaster=0x{CasterId:X} staticTarget=0x{TargetId:X}",
                _ => string.Empty,
            };
        }
    }

    private sealed record CaptureScope(uint TerritoryId);

    private readonly record struct KnownVfx(
        string Path,
        ulong CasterId,
        ulong TargetId,
        bool IsStatic,
        Vector3 Position,
        Vector3 Scale,
        VfxRotation Rotation,
        bool HasRun,
        DateTime LastSeenUtc);

    private readonly record struct VfxStructSnapshot(
        Vector3 Position,
        Vector3 Scale,
        VfxRotation Rotation,
        ulong ActorCasterId,
        ulong ActorTargetId,
        ulong StaticCasterId,
        ulong StaticTargetId)
    {
        public static VfxStructSnapshot Empty { get; } = new(
            Vector3.Zero,
            Vector3.Zero,
            default,
            0,
            0,
            0,
            0);
    }

    private sealed record ObjectInfo(
        string Name,
        ObjectKind ObjectKind,
        ulong GameObjectId,
        uint EntityId,
        uint BaseId,
        uint LayoutId,
        uint GimmickId,
        int EventState,
        uint EventId,
        bool Targetable,
        Vector3 Position,
        float? Distance);
}
