using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Henchman.Features.BringYourXGame;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using Underlings.Extensions.Numerics;
using Underlings.GameHelpers;
using Underlings.TaskManager;

namespace Henchman.Tasks;

internal static class MovementTasks
{
    private const uint TeleportActionId = 5;

    private static MovementOptions Options => new()
    {
            UseMount         = C.UseMount,
            MountId          = C.MountId,
            UseMountRoulette = C.UseMountRoulette,
            MinRunDistance   = C.MinRunDistance,
            MinMountDistance = C.MinMountDistance,
            HandleCombat     = token => HandleHaters(token: token)
    };

    private static async Task<bool> IsBusy(CancellationToken token)
    {
        if (Svc.Condition[ConditionFlag.InCombat] && !HandlingHaters)
        {
            await HandleHaters(token: token);
        }

        // Hater cleanup must approach its target before it can end combat.
        if (HandlingHaters)
        {
            unsafe
            {
                return Underlings.Helpers.Utils.IsOccupied() ||
                       (Player.Object?.IsCasting ?? false) ||
                       Player.IsMoving || Player.IsAnimationLocked ||
                       GameMain.Instance()->TerritoryLoadState != 2;
            }
        }

        return Player.IsBusy;
    }

    private static Func<bool> MakePositionStallDetector(TimeSpan window)
    {
        Func<bool>? noProgress     = null;
        var         wasPathfinding = false;

        return () =>
               {
                   if (Vnavmesh.SimpleMovePathfindInProgress.Invoke())
                   {
                       wasPathfinding = true;
                       noProgress     = null;
                       return false;
                   }

                   if (wasPathfinding || noProgress == null)
                   {
                       noProgress     = StallDetectors.NoProgress(() => Player.Position, (a, b) => Vector3.Distance(a, b) < 1f, window);
                       wasPathfinding = false;
                   }

                   return noProgress();
               };
    }

    internal static async Task WaitForPathToSettle(string description = "Wait for path to settle", CancellationToken token = default)
    {
        using var scope = new TaskDescriptionScope(description);

        var stuckDetector = MakePositionStallDetector(TimeSpan.FromSeconds(6));
        var stallCount    = 0;

        while (Vnavmesh.PathIsRunning.Invoke() || Vnavmesh.NavPathfindInProgress.Invoke())
        {
            token.ThrowIfCancellationRequested();

            if (stuckDetector())
            {
                stallCount++;
                TaskLog.Warning($"{description}: stuck, attempt {stallCount}/3");
                ErrorThrowIf(stallCount >= 3, $"{description}: player made no progress after {stallCount} jump-recovery attempts.");

                unsafe
                {
                    ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
                }

                var positionAfterJump = Player.Position;
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                if (Vector3.Distance(Player.Position, positionAfterJump) < 1f)
                    await Vnavmesh.StopMovementAsync();

                stuckDetector = MakePositionStallDetector(TimeSpan.FromSeconds(6));
            }

            await Task.Delay(GeneralDelayMs, token);
        }
    }

    internal static async Task<bool> Mount(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Player.Mounted) return true;
        if (!C.UseMount || !Player.RidingUnlocked) return false;
        using var scope = new TaskDescriptionScope("Mounting");
        await WaitWhileAsync(() => IsBusy(token), "Waiting for Player Status not busy!", token);
        if (!Player.CanMount)
        {
            TaskLog.Debug("Can not mount in current territory.");
            return false;
        }

        await CheckIfPlayerIsStunned(token);

        bool useRoulette;
        unsafe
        {
            useRoulette = C.UseMountRoulette || !PlayerState.Instance()->IsMountUnlocked(C.MountId);
        }

        var actionType = useRoulette
                                 ? ActionType.GeneralAction
                                 : ActionType.Mount;
        var actionId = useRoulette
                               ? 9u
                               : C.MountId;

        var castTime      = Player.GetAdjustedCastTime(actionType, actionId);
        var deadGapBuffer = TimeSpan.FromSeconds(3);

        var step = new ResilientStep(
                                     "Mount",
                                     () =>
                                     {
                                         unsafe
                                         {
                                             if (ActionManager.Instance()->GetActionStatus(actionType, actionId) == 0)
                                                 ActionManager.Instance()->UseAction(actionType, actionId);
                                         }

                                         return Task.CompletedTask;
                                     },
                                     () => Player.Mounted,
                                     () => StallDetectors.FlagMismatch(
                                                                       () => Player.IsBusy,
                                                                       () => Player.Mounted,
                                                                       castTime + deadGapBuffer),
                                     async () =>
                                     {
                                         if (Svc.Condition[ConditionFlag.InCombat])
                                         {
                                             await HandleHaters(token: token);
                                         }

                                         await WaitWhileAsync(() => Player.IsBusy, "Wait while Player is busy", token);
                                     },
                                     3,
                                     castTime + deadGapBuffer + TimeSpan.FromSeconds(10));

        await step.RunAsync(token);
        return true;
    }

    internal static async Task<bool> Mount(uint mountId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Player.RidingUnlocked) return false;
        unsafe
        {
            if (Player.Mounted && Player.BattleChara->Mount.MountId == mountId) return true;
        }

        using var scope = new TaskDescriptionScope("Mounting");
        await WaitWhileAsync(() => IsBusy(token), "Waiting for Player Status not busy!", token);
        if (!Player.CanMount)
        {
            TaskLog.Debug("Can not mount in current territory.");
            return false;
        }

        await CheckIfPlayerIsStunned(token);
        unsafe
        {
            var actionManager = ActionManager.Instance();
            if (PlayerState.Instance()->IsMountUnlocked(mountId))
            {
                if (actionManager->GetActionStatus(ActionType.Mount, mountId) != 0) return false;
                actionManager->UseAction(ActionType.Mount, mountId);
            }
            else
                return false;
        }

        await WaitUntilAsync(() => Player.Mounted, "Waiting for Mount", token);
        return true;
    }

    internal static async Task Dismount(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope("Dismounting");

        if (!Player.Mounted) return;

        TaskLog.Debug("Dismounting");
        var deadline    = DateTime.UtcNow.AddSeconds(20);
        var nextAttempt = DateTime.MinValue;
        while (Svc.Condition[ConditionFlag.InFlight] || Player.Mounted)
        {
            token.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;
            ErrorThrowIf(now >= deadline, "Could not dismount within 20 seconds.");
            if (now >= nextAttempt && Player.Mounted && IsActionUsable(ActionType.GeneralAction, 23))
            {
                // In flight, the action can land the mount without dismissing it.
                UseAction(ActionType.GeneralAction, 23);
                nextAttempt = now.AddMilliseconds(750);
            }
            await Task.Delay(GeneralDelayMs, token);
        }
    }

    internal static async Task DismountNearTarget(IGameObject target, CancellationToken token = default)
    {
        if (!Svc.Condition[ConditionFlag.InFlight])
        {
            await Dismount(token);
            return;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            ErrorThrowIf(!target.IsValid() || target.IsDead, $"Lost target {target.Name} before landing.");
            var targetFloor = Vnavmesh.QueryMeshPointOnFloor.Invoke(target.Position with { Y = target.Position.Y + 2f }, false, 3f);
            if (targetFloor is null || MathF.Abs(targetFloor.Value.Y - target.Position.Y) > 3f)
            {
                var deadline = DateTime.UtcNow.AddSeconds(1);
                await WaitWhileAsync(() => Svc.Condition[ConditionFlag.InFlight] &&
                                           DateTime.UtcNow < deadline && Player.DistanceTo(target.Position) <= 3f,
                                     $"Waiting for touchdown near {target.Name}", token);
                if (!Svc.Condition[ConditionFlag.InFlight])
                {
                    await Dismount(token);
                    return;
                }

                ErrorThrow($"No landable ground near {target.Name}.");
            }

            if (FindLandingFloor(Player.Position) is { } floor)
            {
                var path = await Vnavmesh.NavPathfindCancelable.Invoke(floor, targetFloor!.Value, false, token);
                if (path.Count > 0 && path.TotalDistance() <= target.HitboxRadius + 20f)
                {
                    await Dismount(token);
                    return;
                }
            }

            if (attempt == 0)
            {
                var flightPath = await Vnavmesh.NavPathfindCancelable.Invoke(Player.Position, targetFloor!.Value, true, token);
                ErrorThrowIf(flightPath.Count == 0, $"Could not fly to landable ground near {target.Name}.");
                await Vnavmesh.WaitForMovementStopAsync(token);
                Vnavmesh.PathMoveTo.Invoke(flightPath, true);
                await WaitForPathToSettle($"Fly to landable ground near {target.Name}", token);
            }
        }

        ErrorThrow($"No safe landing with a short walking route to {target.Name}.");
    }

    private static Vector3? FindLandingFloor(Vector3 position)
    {
        var probe = position with { Y = position.Y + 1f };
        // A broad probe can prefer higher ground beside the player.
        ReadOnlySpan<float> searchRadii = [0.05f, 1f];
        foreach (var radius in searchRadii)
        {
            if (Vnavmesh.QueryMeshPointOnFloor.Invoke(probe, false, radius) is { } floor &&
                position.Y - floor.Y is >= -1f and <= 3f &&
                Vector2.Distance(position.ToVector2(), floor.ToVector2()) <= 0.75f)
                return floor;
        }

        return null;
    }

    internal static async Task MoveToStationaryObject(
            Vector3           interactablePosition,
            uint              baseId,
            bool              stopAtDistance = false,
            float             distance       = 5f,
            CancellationToken token          = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope($"Move To Object {baseId}");
        if (Player.DistanceTo(interactablePosition) <= distance) return;
        // Keep stopAtDistance for private callers; MTR uses the game's interaction range.
        await P!.Navigator.PathToInteractableAsync(Player.TerritoryId, interactablePosition, baseId, token);
    }

    internal static async Task<bool> MoveToMovingObject(
            IGameObject       gameObject,
            float             distance        = 3f,
            bool              recheckPosition = false,
            CancellationToken token           = default)
    {
        await MoveToMovingObjectInternal(gameObject, distance, recheckPosition, token);
        if (!Svc.Condition[ConditionFlag.Unconscious]) return true;

        await Vnavmesh.StopMovementAsync();
        await HandlePlayerDeath(token);
        return false;
    }

    private static async Task MoveToMovingObjectInternal(
            IGameObject       gameObject,
            float             distance        = 3f,
            bool              recheckPosition = false,
            CancellationToken token           = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope("Move To moving Object");
        if (Svc.Condition[ConditionFlag.Unconscious]) return;
        var entityId = gameObject.EntityId;
        bool ReadyToCheckApproach() => Svc.Condition[ConditionFlag.Unconscious] ||
                                      !gameObject.IsValid() || gameObject.EntityId != entityId ||
                                      Vnavmesh.PathIsRunning.Invoke() ||
                                      (recheckPosition && !Vnavmesh.SimpleMovePathfindInProgress.Invoke());

        if (recheckPosition ? gameObject.IsInAttackRange() : Player.DistanceTo(gameObject.Position) < distance) return;
        await WaitUntilAsync(async () => Svc.Condition[ConditionFlag.Unconscious] ||
                                        (Vnavmesh.NavIsReady.Invoke() && !await IsBusy(token)), "Wait for navmesh", token);
        if (Svc.Condition[ConditionFlag.Unconscious] || !gameObject.IsValid() || gameObject.EntityId != entityId ||
            gameObject is IBattleNpc { IsDead: true }) return;
        if (recheckPosition && gameObject.IsInAttackRange()) return;
        var position = gameObject.Position;

        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(position, Svc.Condition[ConditionFlag.InFlight] || (Player.DistanceTo(position) > 25 && Player.Mounted && Player.CanFly), token), $"Could not find path to {gameObject.Position}");
        await WaitUntilAsync(ReadyToCheckApproach, "Wait for pathing to start", token, TimeSpan.FromSeconds(75));
        if (Svc.Condition[ConditionFlag.Unconscious] || !gameObject.IsValid() || gameObject.EntityId != entityId)
        {
            await Vnavmesh.StopMovementAsync();
            return;
        }

        if (!Player.Mounted && Player.DistanceTo(position) > C.MinRunDistance) UseSprint();
        if (recheckPosition)
        {
            var stuckDetector = MakePositionStallDetector(TimeSpan.FromSeconds(6));
            var stallCount    = 0;

            while (!Svc.Condition[ConditionFlag.Unconscious])
            {
                token.ThrowIfCancellationRequested();
                if (!gameObject.IsValid() || gameObject.EntityId != entityId || gameObject is IBattleNpc { IsDead: true })
                {
                    await Vnavmesh.StopMovementAsync();
                    return;
                }
                if (gameObject.IsInAttackRange() || ReachedMovingObject(gameObject, position, distance))
                {
                    await Vnavmesh.StopMovementAsync();
                    break;
                }

                if (Vector3.Distance(position, gameObject.Position) > gameObject.HitboxRadius)
                {
                    var destination = gameObject.Position;
                    if (await Vnavmesh.TryStartSimpleMoveAsync(destination, Player.Mounted && Player.CanFly, token))
                    {
                        await WaitUntilAsync(ReadyToCheckApproach, "Wait for pathing to start", token);
                        if (Svc.Condition[ConditionFlag.Unconscious]) return;
                        position = destination;
                    }
                    else
                        TaskLog.Verbose($"Move to moving object {gameObject.Name}: repath busy, retrying next tick");
                }

                if (stuckDetector())
                {
                    stallCount++;
                    TaskLog.Warning($"Move to moving object {gameObject.Name}: stuck on approach, attempt {stallCount}/3");
                    ErrorThrowIf(stallCount >= 3, $"Stuck approaching {gameObject.Name}: player made no progress after {stallCount} jump-recovery attempts.");

                    unsafe
                    {
                        ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
                    }

                    var positionAfterJump = Player.Position;
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    if (Svc.Condition[ConditionFlag.Unconscious]) return;
                    if (Vector3.Distance(Player.Position, positionAfterJump) < 1f)
                        await Vnavmesh.StopMovementAsync();

                    position = gameObject.Position;
                    ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(position, Player.Mounted && Player.CanFly, token), $"Could not find path to {position}");
                    await WaitUntilAsync(ReadyToCheckApproach, "Wait for pathing to start", token);
                    if (Svc.Condition[ConditionFlag.Unconscious]) return;
                    stuckDetector = MakePositionStallDetector(TimeSpan.FromSeconds(6));
                }

                await Task.Delay(GeneralDelayMs, token);
            }
        }
        else
            await WaitUntilAsync(() => Svc.Condition[ConditionFlag.Unconscious] || IsPlayerInPositionRange2D(new Vector2(position.X, position.Z), distance), "Check for distance", token);
    }

    private static bool ReachedMovingObject(IGameObject target, Vector3 destination, float distance) =>
        Player.DistanceTo(destination) < distance && Player.DistanceTo(target.Position) < distance &&
        !Vnavmesh.SimpleMovePathfindInProgress.Invoke() && !Vnavmesh.PathIsRunning.Invoke();

    internal static async Task MoveTo(Vector3 position, bool mount = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope($"Move To {position}");
        if (Player.DistanceTo(position) < 1) return;
        if (mount) await Mount(token);
        await P!.Navigator.PathToAsync(Player.TerritoryId, position, token);
    }

    internal static async Task MoveCloseToPlayer(Vector3 position, ulong CID, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope($"Move To {position}");
        await WaitUntilAsync(async () => Vnavmesh.NavIsReady.Invoke() && !await IsBusy(token), "Wait for navmesh", token);
        await Task.Delay(2 * GeneralDelayMs, token);
        if (Player.DistanceTo(position) < 2) return;
        if (Player.DistanceTo(position) > C.MinMountDistance) await Mount(token);
        if (!Player.Mounted && Player.DistanceTo(position) > C.MinRunDistance) UseSprint();
        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(position, Player.Mounted && Player.CanFly, token), $"Could not find path to {position}");
        await WaitUntilAsync(() => Vnavmesh.PathIsRunning.Invoke(), "Wait for pathing to finish", token);
        await WaitUntilAsync(async () =>
                             {
                                 if (Svc.Objects.OfType<IPlayerCharacter>()
                                        .TryGetFirst(x => x.GetContentId() == CID, out var boss))
                                 {
                                     if (Player.DistanceTo(boss!.Position) < 2)
                                     {
                                         await Vnavmesh.StopMovementAsync();
                                         return true;
                                     }
                                 }

                                 return false;
                             }, "Wait until close to player", token);
    }

    internal static async Task MoveToArea(Vector3 position, CancellationToken token                             = default) => await Underlings.TaskManager.MovementTasks.MoveToArea(position, Options, 50f, token);
    internal static async Task MoveToArea(Vector3 position, float             distance, CancellationToken token = default) => await Underlings.TaskManager.MovementTasks.MoveToArea(position, Options, distance, token);

    internal static async Task TeleportTo(uint territoryId, uint aetheryteTerritoryId, uint aetheryteId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Player.TerritoryId != aetheryteTerritoryId && Player.TerritoryId != territoryId)
        {
            using var scope = new TaskDescriptionScope($"Teleport to {territoryId}");
            await TeleportToCore($"Teleport to {territoryId}", aetheryteId,
                                 () => Player.TerritoryId == aetheryteTerritoryId || Player.TerritoryId == territoryId, token);
        }
    }

    internal static async Task TeleportTo(uint aetheryteId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var territory = Svc.Data.GetExcelSheet<Aetheryte>()
                           .GetRow(aetheryteId)
                           .Territory.Value;

        if (Player.TerritoryId != territory.RowId)
        {
            var destinationName = Svc.Data.Excel.GetSheet<Aetheryte>()
                                     .GetRow(aetheryteId)
                                     .PlaceName.Value.Name.ExtractText();
            using var scope = new TaskDescriptionScope($"Teleport to aetheryte {destinationName} ({aetheryteId})");
            await TeleportToCore($"Teleport to {destinationName}", aetheryteId, () => Player.TerritoryId == territory.RowId, token);

            await WaitWhileAsync(() => IsBusy(token), "Wait for meshing/transition", token);
            await WaitUntilAsync(() => Vnavmesh.NavIsReady.Invoke(), "Wait for meshing/transition", token);
        }
    }

    private static async Task TeleportToCore(string name, uint aetheryteId, Func<bool> succeeded, CancellationToken token)
    {
        await CheckIfPlayerIsStunned(token);
        await WaitWhileAsync(() => IsBusy(token), "Wait while Player is busy", token);

        var castTime      = Player.GetAdjustedCastTime(ActionType.Action, TeleportActionId);
        var deadGapBuffer = TimeSpan.FromSeconds(5);

        var step = new ResilientStep(
                                     name,
                                     () =>
                                     {
                                         bool success;
                                         unsafe
                                         {
                                             success = Telepo.Instance()->Teleport(aetheryteId, 0);
                                         }

                                         if (!success)
                                             throw new InvalidOperationException($"Teleport to Aetheryte {aetheryteId} failed.");
                                         return Task.CompletedTask;
                                     },
                                     succeeded,
                                     () => StallDetectors.CastInterrupted(
                                                                          () => Player.IsCasting,
                                                                          () => Player.CastActionId,
                                                                          TeleportActionId,
                                                                          () => Player.CurrentCastTime,
                                                                          () => Player.TotalCastTime),
                                     async () =>
                                     {
                                         if (Svc.Condition[ConditionFlag.InCombat])
                                         {
                                             await HandleHaters(token: token);
                                         }
                                     },
                                     3,
                                     castTime + deadGapBuffer + TimeSpan.FromSeconds(20));

        await step.RunAsync(token);
    }

    // Used by the private transition test; regular zone travel uses MappingTheRealm.
    internal static async Task MoveToNextZone(Vector3 zoneTransitionPosition, uint nextTerritoryId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await WaitWhileAsync(() => IsBusy(token), "Wait for VNav/Player", token);
        await WaitUntilAsync(() => Vnavmesh.NavIsReady.Invoke(), "Wait for VNav/Player", token);
        using var scope = new TaskDescriptionScope($"Move to Zone {nextTerritoryId}");
        await Mount(token);
        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(zoneTransitionPosition, Player.Mounted && Player.CanFly, token),
                     $"Could not find path to {zoneTransitionPosition}");
        await WaitUntilAsync(() => Vnavmesh.PathIsRunning.Invoke(), "Wait for pathing to start", token);

        if (!Player.Mounted) UseSprint();

        await WaitUntilAsync(() => Svc.Condition[ConditionFlag.BetweenAreas], "Wait for area change start", token);
        await Vnavmesh.StopMovementAsync();
        await WaitWhileAsync(() => Svc.Condition[ConditionFlag.BetweenAreas], "Wait for area change end", token);
        await WaitUntilAsync(() => Player.TerritoryId == nextTerritoryId, "Check for right territory", token);
    }

    internal static async Task<bool> RoamUntilTargetNearby(List<Vector3> pointList, uint targetNameId, bool gotKilledWhileDetour, bool detourForARanks, string searchDescription, float distanceToSpot = 30f, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope        = new TaskDescriptionScope("Roam until Target nearby");
        var       path         = SortListByDistance(pointList);
        uint      killedARanks = 0;
        var       checkARanks  = detourForARanks && !gotKilledWhileDetour;
        var       stopDistance = checkARanks ? distanceToSpot : 70f;
        await WaitWhileAsync(() => IsBusy(token), "Wait for VNav/Player", token);
        await WaitUntilAsync(() => Vnavmesh.NavIsReady.Invoke(), "Wait for VNav/Player", token);
        foreach (var point in path)
        {
            token.ThrowIfCancellationRequested();
            bool InScanRange() => Player.DistanceTo(point.ToVector2()) < stopDistance;

            var foundARank = false;
            if (!InScanRange())
            {
                if (C.UseMount && Player.DistanceTo(point) > C.MinMountDistance)
                    await Mount(token);

                if (!Player.Mounted && Player.DistanceTo(point) > C.MinRunDistance) UseSprint();

                TaskLog.Verbose($"Roaming from {Player.Position} to scan point {point}.");
#if DEBUG || PRIVATE
                ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(point, Player.Mounted && Player.CanFly, token), $"Could not find path from {Player.Position} to {point}");
#else
                if (WarningIf(!await Vnavmesh.TryStartSimpleMoveAsync(point, Player.Mounted && Player.CanFly, token),
                              $"Could not find path from {Player.Position} to {point}. Skipping to next!"))
                    continue;
#endif
                var noProgress = MakePositionStallDetector(TimeSpan.FromSeconds(6));
                var stalled    = false;
                await WaitUntilAsync(() =>
                {
                    foundARank = checkARanks && FindNearbyARank() is not null;
                    if (foundARank || InScanRange()) return true;
                    if (!Vnavmesh.SimpleMovePathfindInProgress.Invoke() && !Vnavmesh.PathIsRunning.Invoke()) return true;
                    return stalled = noProgress();
                }, searchDescription, token);
                await Vnavmesh.StopMovementAsync();
                if (stalled)
                    TaskLog.Warning($"No movement progress near {Player.Position} while approaching scan point {point}. Skipping to the next point.");
                else
                    WarningIf(!foundARank && !InScanRange(), $"Path ended before reaching scan range of {point}.");
            }
            else
            {
                foundARank = checkARanks && FindNearbyARank() is not null;
            }

            if (foundARank && FindNearbyARank() is { } detourTarget)
            {
                if (!await KillTarget(detourTarget, token))
                    return false;

                killedARanks++;

                var isDummyTarget = targetNameId == int.MaxValue;
                var exVersion = Svc.Data.GetExcelSheet<TerritoryType>()
                                   .GetRow(Player.TerritoryId)
                                   .ExVersion.RowId;

                if ((isDummyTarget && exVersion == 0 && killedARanks == 1) ||
                    (isDummyTarget && exVersion > 0  && killedARanks == 2))
                    return true;
            }

            if (GetMobNearby(targetNameId) is { } mob)
            {
                if (TaskName == "Bring Your B Game" && C.TrackBRankSpots)
                {
                    if (TryGetFeature<BringYourXGameUI>(out var plugin))
                    {
                        if (!plugin!.FoundSpawns.Any(x => x.ToVector2()
                                                           .IsWithinRadius(mob.Position.ToVector2())))
                        {
                            plugin.FoundSpawns.Add(new Vector3(MathF.Round(mob.Position.X, 2), MathF.Round(mob.Position.Y, 2), MathF.Round(mob.Position.Z, 2)));
                            plugin.PossibleSpawnPoints.Remove(point);
                        }
                    }
                }

                return true;
            }
        }

        return true;
    }

    private static IBattleNpc? FindNearbyARank() => Svc.Objects.OfType<IBattleNpc>()
        .FirstOrDefault(x => Svc.Data.GetExcelSheet<NotoriousMonster>()
            .Any(mark => mark.BNpcBase.RowId == x.BaseId && mark.Rank == 2)) is { Level: <= 70, IsDead: false } mob ? mob : null;

    internal static async Task UseFerry(uint ferryNpcId, ReadOnlySeString? ferrySelection, ReadOnlySeString ferryConfirmaton, string logDestination, CancellationToken token = default)
    {
        await InteractWithByBaseId(ferryNpcId, token);
        var ferryNpc = Svc.Data.GetExcelSheet<ENpcBase>()
                          .GetRow(ferryNpcId);
        if (ferryNpc.ENpcData.Count > 1 && ferryNpc.ENpcData.Count(x => x.Is<Warp>()) > 1)
            await WaitUntilAsync(() => TrySelectSpecificEntry(ferrySelection!.Value), $"Select passage to {logDestination}", token);
        await WaitUntilAsync(() => ConfirmSpecificSelectOk(ferryConfirmaton), $"Confirm passage to {logDestination}", token);
        await WaitWhileAsync(() => IsPlayerBusy, "Waiting for transition", token);
    }

    private static async Task CheckIfPlayerIsStunned(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        uint[] paralyzeIds = { 17, 216, 482, 988, 3463, 3963 };
        if (paralyzeIds.Any(x => Player.Status.Any(y => y.StatusId == x))) await WaitWhileAsync(() => paralyzeIds.Any(x => Player.Status.Any(y => y.StatusId == x)), "Wait for paralyze status to end", token);
    }

    internal static async Task TravelToTerritory(uint territoryId, Vector3 destinationPosition, CancellationToken token = default, uint interactableBaseId = 0)
    {
        var closestAetheryte = GetAetheryte(territoryId, destinationPosition);
        if (closestAetheryte != 0 && !IsAetheryteUnlocked(closestAetheryte))
        {
            // The old zone detours also attuned these crystals; routing alone does not.
            switch (territoryId)
            {
                case 139 when !destinationPosition.ToVector2().IsWithinRadius(new Vector2(-460f, 150f), 150f):
                    await AttuneIfNeeded(137, new Vector3(-15f, 70.6f, 7f), 12, token);
                    await AttuneIfNeeded(139, new Vector3(427f, 4.11f, 92f), 15, token);
                    break;
                case 146:
                    await AttuneIfNeeded(146, new Vector3(-153.345f, 26.138f, -418.237f), 19, token);
                    break;
                case 152:
                    await AttuneIfNeeded(152, new Vector3(-191f, 4.44f, 297f), 4, token);
                    break;
                case 154:
                    await AttuneIfNeeded(154, new Vector3(-34f, -40.45f, 232f), 7, token);
                    break;
                case 155:
                    await AttuneIfNeeded(155, new Vector3(229f, 312f, -238f), 23, token);
                    break;
                case 180:
                    await AttuneIfNeeded(180, new Vector3(-114f, 64.65f, -216f), 16, token);
                    break;
            }
        }

        if (interactableBaseId == 0)
            await P!.Navigator.PathToAsync(territoryId, destinationPosition, token);
        else
            await P!.Navigator.PathToInteractableAsync(territoryId, destinationPosition, interactableBaseId, token);
    }

    private static async Task AttuneIfNeeded(uint territoryId, Vector3 position, uint aetheryteId, CancellationToken token)
    {
        if (IsAetheryteUnlocked(aetheryteId)) return;
        await P!.Navigator.PathToInteractableAsync(territoryId, position, aetheryteId, token);
        await InteractWithByBaseId(aetheryteId, token);
        await WaitPulseConditionAsync(() => Svc.Condition[ConditionFlag.OccupiedInEvent], "Wait for attunement", token);
    }
}
