using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using Henchman.Features.BringYourXGame;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using Underlings.Extensions.Numerics;
using Underlings.GameHelpers;
using Underlings.TaskManager;
using SharedMovementTasks = Underlings.TaskManager.MovementTasks;

namespace Henchman.Tasks;

internal static class MovementTasks
{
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

    internal static async Task<bool> MountForMovement(Vector3 destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Player.Mounted) return true;
        var policy = P!.Navigator.GetMovementPolicy();
        if (!policy.UseMount || !Player.RidingUnlocked || Player.DistanceTo(destination) < policy.MinMountDistance) return false;
        await WaitWhileAsync(() => IsBusy(token), "Waiting for Player Status not busy!", token);
        if (!Player.CanMount)
        {
            TaskLog.Debug("Can not mount in current territory.");
            return false;
        }

        await CheckIfPlayerIsStunned(token);

        return await SharedMovementTasks.Mount(new MovementOptions
        {
            MountId          = policy.MountId,
            UseMountRoulette = policy.UseMountRoulette,
            HandleCombat     = ct => HandleHaters(token: ct)
        }, token);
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

    internal static async Task<bool> ApproachCombatTarget(IGameObject target, CancellationToken token)
    {
        if (!await MoveToMovingObject(target, recheckPosition: true, token: token)) return false;

        var wasInFlight = Svc.Condition[ConditionFlag.InFlight];
        await DismountNearTarget(target, token);
        return !wasInFlight || !target.IsValid() || target.IsDead || target.IsInAttackRange() ||
               await MoveToMovingObject(target, recheckPosition: true, token: token);
    }

    private static async Task DismountNearTarget(IGameObject target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool InFlight() => Svc.Condition[ConditionFlag.InFlight];

        if (!InFlight())
        {
            await Dismount(token);
            return;
        }

        var entityId = target.EntityId;
        void CheckTarget() => ErrorThrowIf(!target.IsValid() || target.EntityId != entityId || target.IsDead,
                                           $"Lost target {target.Name} before landing.");
        CheckTarget();
        var targetPosition = target.Position;
        var destination = FindTargetWalkPoint(targetPosition);
        var from = Player.Position;
        var points = FindLandingCandidates(from, targetPosition, destination);
        var flightAttempts = 0;
        var failedVoxelSearch = false;
        foreach (var landing in points.OrderBy(point => Vector3.DistanceSquared(from, point)))
        {
            token.ThrowIfCancellationRequested();
            if (!InFlight())
            {
                await Dismount(token);
                return;
            }

            CheckTarget();
            if (!await HasShortLandingWalk(landing, destination, target.HitboxRadius + 20f, token))
            {
                TaskLog.Verbose($"Landing near {target.Name}: rejected {landing}, no short walking path to {destination}.");
                continue;
            }

            CheckTarget();
            if (InFlight() && !IsAboveLandingFloor(Player.Position, landing))
            {
                if (flightAttempts >= 3) break;
                var flight = await Vnavmesh.TryPathfindCandidateAsync(Player.Position, landing, true, token);
                if (flight is null)
                {
                    failedVoxelSearch = true;
                    continue;
                }
                if (flight.Count == 0)
                {
                    TaskLog.Verbose($"Landing near {target.Name}: no flight path to {landing}.");
                    continue;
                }

                await Vnavmesh.WaitForMovementStopAsync(token);
                CheckTarget();
                if (InFlight())
                {
                    flightAttempts++;
                    TaskLog.Verbose($"Landing near {target.Name}: flying from {Player.Position} to {landing}.");
                    try
                    {
                        Vnavmesh.PathMoveTo.Invoke(flight, true);
                        await WaitUntilAsync(() => !InFlight() || !Vnavmesh.PathIsRunning.Invoke(),
                                             $"Fly to landing point near {target.Name}", token, TimeSpan.FromSeconds(12));
                    }
                    catch (TimeoutException)
                    {
                        TaskLog.Verbose($"Landing near {target.Name}: flight to {landing} timed out at {Player.Position}.");
                    }
                    finally
                    {
                        await Vnavmesh.StopMovementAsync();
                    }
                }
            }

            if (!InFlight())
            {
                await Dismount(token);
                return;
            }

            if (!IsAboveLandingFloor(Player.Position, landing))
            {
                TaskLog.Verbose($"Landing near {target.Name}: stopped at {Player.Position}, outside touchdown range of {landing}.");
                continue;
            }

            CheckTarget();
            var currentTargetPosition = target.Position;
            if (Vector3.DistanceSquared(currentTargetPosition, targetPosition) > 3f * 3f &&
                !await HasShortLandingWalk(landing, FindTargetWalkPoint(currentTargetPosition), target.HitboxRadius + 20f, token))
            {
                TaskLog.Verbose($"Landing near {target.Name}: {landing} is no longer within a short walk of {currentTargetPosition}.");
                continue;
            }

            if (InFlight() && !IsAboveLandingFloor(Player.Position, landing)) continue;
            await Dismount(token);
            return;
        }

        if (failedVoxelSearch && InFlight())
            throw new Vnavmesh.CandidatePathsUnavailableException($"No usable landing near {target.Name} at {targetPosition} after a vnavmesh voxel search error.");

        ErrorThrowIf(InFlight(), $"No safe landing with a short walking route to {target.Name} at {targetPosition} from {Player.Position}.");
        await Dismount(token);
    }

    private static bool IsAboveLandingFloor(Vector3 position, Vector3 floor) =>
        position.Y - floor.Y is >= -1f and <= 3f &&
        Vector2.DistanceSquared(position.ToVector2(), floor.ToVector2()) <= 1.25f * 1.25f;

    private static Vector3 FindTargetWalkPoint(Vector3 position) =>
        Vnavmesh.QueryMeshNearestPoint.Invoke(position, 3f, 3f) is { } nearby &&
        Vector3.DistanceSquared(nearby, position) <= 3f * 3f ? nearby : position;

    private static HashSet<Vector3> FindLandingCandidates(Vector3 from, Vector3 target, Vector3 destination)
    {
        var points = new HashSet<Vector3>();
        if (FindLandingFloor(from, maxDrop: 15f) is { } belowPlayer) points.Add(belowPlayer);
        if (FindLandingFloor(destination) is { } atDestination) points.Add(atDestination);
        if (Vnavmesh.QueryMeshPointOnFloor.Invoke(target with { Y = target.Y + 2f }, false, 3f) is { } nearTarget &&
            MathF.Abs(nearTarget.Y - target.Y) <= 3f)
            points.Add(nearTarget);

        // shortcut: sample two rings around the mob, increase coverage if terrain between probes is missed.
        Vector3[] directions = [new(1, 0, 0), new(-1, 0, 0), new(0, 0, 1), new(0, 0, -1),
                                new(0.707f, 0, 0.707f), new(-0.707f, 0, 0.707f),
                                new(0.707f, 0, -0.707f), new(-0.707f, 0, -0.707f)];
        foreach (var distance in new[] { 3f, 7f })
        foreach (var direction in directions)
        {
            var probe = target + direction * distance + new Vector3(0, 2f, 0);
            if (FindLandingFloor(probe, maxDrop: 8f, maxOffset: 1.5f) is { } side) points.Add(side);
        }

        return points;
    }

    private static async Task<bool> HasShortLandingWalk(Vector3 floor, Vector3 destination, float maxDistance, CancellationToken token)
    {
        if (floor == destination) return true;
        if (Vector3.DistanceSquared(floor, destination) > maxDistance * maxDistance) return false;

        var path = await Vnavmesh.NavPathfindCancelable.Invoke(floor, destination, false, token);
        if (path.Count == 0) return false;
        var endIndex = path.Count - 1;
        // Some vnavmesh versions append the requested endpoint to a partial path.
        if (Vector3.DistanceSquared(path[endIndex], destination) < 0.01f) endIndex--;
        return endIndex >= 0 && Vector3.DistanceSquared(path[endIndex], destination) <= 2.5f * 2.5f &&
               Vector3.Distance(floor, path[0]) + path.TotalDistance() + Vector3.Distance(path[^1], destination) <= maxDistance;
    }

    private static Vector3? FindLandingFloor(Vector3 position, float maxDrop = 3f, float maxOffset = 0.75f)
    {
        var probe = position with { Y = position.Y + 1f };
        // A broad probe can prefer higher ground beside the player.
        ReadOnlySpan<float> searchRadii = [0.05f, MathF.Max(1f, maxOffset)];
        foreach (var radius in searchRadii)
        {
            if (Vnavmesh.QueryMeshPointOnFloor.Invoke(probe, false, radius) is { } floor &&
                position.Y - floor.Y >= -1f && position.Y - floor.Y <= maxDrop &&
                Vector2.DistanceSquared(position.ToVector2(), floor.ToVector2()) <= maxOffset * maxOffset)
                return floor;
        }

        return null;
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
        var policy = P!.Navigator.GetMovementPolicy();
        bool CanFlyOnApproach() => policy.UseMount && policy.UseFlight && Player.Mounted && Player.CanFly;

        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(position, CanFlyOnApproach() &&
            (Svc.Condition[ConditionFlag.InFlight] || Player.DistanceTo(position) > 25), token), $"Could not find path to {gameObject.Position}");
        try
        {
            await WaitUntilAsync(ReadyToCheckApproach, "Wait for pathing to start", token, TimeSpan.FromSeconds(75));
            if (Svc.Condition[ConditionFlag.Unconscious] || !gameObject.IsValid() || gameObject.EntityId != entityId)
                return;

            if (policy.UseSprint && !Player.Mounted && Player.DistanceTo(position) >= policy.MinRunDistance) UseSprint();
            if (recheckPosition)
            {
                var stuckDetector = SharedMovementTasks.MakePositionStallDetector(TimeSpan.FromSeconds(6));
                var stallCount    = 0;

                while (!Svc.Condition[ConditionFlag.Unconscious])
                {
                    token.ThrowIfCancellationRequested();
                    if (!gameObject.IsValid() || gameObject.EntityId != entityId || gameObject is IBattleNpc { IsDead: true })
                        return;
                    if (gameObject.IsInAttackRange() || ReachedMovingObject(gameObject, position, distance))
                        break;

                    if (Vector3.Distance(position, gameObject.Position) > gameObject.HitboxRadius)
                    {
                        var destination = gameObject.Position;
                        if (await Vnavmesh.TryStartSimpleMoveAsync(destination, CanFlyOnApproach(), token))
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
                        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(position, CanFlyOnApproach(), token), $"Could not find path to {position}");
                        await WaitUntilAsync(ReadyToCheckApproach, "Wait for pathing to start", token);
                        if (Svc.Condition[ConditionFlag.Unconscious]) return;
                        stuckDetector = SharedMovementTasks.MakePositionStallDetector(TimeSpan.FromSeconds(6));
                    }

                    await Task.Delay(GeneralDelayMs, token);
                }
            }
            else
                await WaitUntilAsync(() => Svc.Condition[ConditionFlag.Unconscious] || IsPlayerInPositionRange2D(new Vector2(position.X, position.Z), distance), "Check for distance", token);
        }
        finally
        {
            await Vnavmesh.StopMovementAsync();
        }
    }

    private static bool ReachedMovingObject(IGameObject target, Vector3 destination, float distance) =>
        Player.DistanceTo(destination) < distance && Player.DistanceTo(target.Position) < distance &&
        !Vnavmesh.SimpleMovePathfindInProgress.Invoke() && !Vnavmesh.PathIsRunning.Invoke();

    internal static async Task MoveTo(Vector3 position, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope($"Move To {position}");
        if (Player.DistanceTo(position) < 1) return;
        await P!.Navigator.PathToAsync(Player.TerritoryId, position, token);
    }

    internal static async Task MoveCloseToPlayer(Vector3 position, ulong CID, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var scope = new TaskDescriptionScope($"Move To {position}");
        await WaitUntilAsync(async () => Vnavmesh.NavIsReady.Invoke() && !await IsBusy(token), "Wait for navmesh", token);
        await Task.Delay(2 * GeneralDelayMs, token);
        if (Player.DistanceTo(position) < 2) return;
        await MountForMovement(position, token);
        var policy = P!.Navigator.GetMovementPolicy();
        if (policy.UseSprint && !Player.Mounted && Player.DistanceTo(position) >= policy.MinRunDistance) UseSprint();
        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(position,
            policy.UseMount && policy.UseFlight && Player.Mounted && Player.CanFly, token), $"Could not find path to {position}");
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

    internal static async Task MoveToArea(Vector3 position, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await WaitWhileAsync(() => IsBusy(token), "Wait for player", token);
        await P!.Navigator.PathToAreaAsync(Player.TerritoryId, position, 50f, token, includeHeight: true);
    }

    internal static Task WaitForHuntTravelReady(CancellationToken token) =>
        WaitUntilAsync(async () => Player.Available && !await IsBusy(token) && IsScreenAndPlayerReady(),
                       "Wait for combat and movement to clear before hunt travel", token, TimeSpan.FromSeconds(30));

    internal static Task MoveToArea(Vector3 position, float distance, CancellationToken token = default)
    {
        var policy = P!.Navigator.GetMovementPolicy();
        var options = new MovementOptions
        {
            UseMount         = policy.UseMount,
            UseFlight        = policy.UseMount && policy.UseFlight,
            MountId          = policy.MountId,
            UseMountRoulette = policy.UseMountRoulette,
            MinRunDistance   = policy.UseSprint ? policy.MinRunDistance : float.PositiveInfinity,
            MinMountDistance = policy.MinMountDistance,
            HandleCombat     = ct => HandleHaters(token: ct)
        };
        return SharedMovementTasks.MoveToArea(position, options, distance, token);
    }

    internal static Task TeleportTo(uint aetheryteId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return SharedMovementTasks.TeleportTo(aetheryteId, new MovementOptions
        {
            HandleCombat = ct => HandleHaters(token: ct)
        }, token);
    }

    // Used by the private transition test; regular zone travel uses MappingTheRealm.
    internal static async Task MoveToNextZone(Vector3 zoneTransitionPosition, uint nextTerritoryId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await WaitWhileAsync(() => IsBusy(token), "Wait for VNav/Player", token);
        await WaitUntilAsync(() => Vnavmesh.NavIsReady.Invoke(), "Wait for VNav/Player", token);
        using var scope = new TaskDescriptionScope($"Move to Zone {nextTerritoryId}");
        await MountForMovement(zoneTransitionPosition, token);
        var policy = P!.Navigator.GetMovementPolicy();
        ErrorThrowIf(!await Vnavmesh.TryStartSimpleMoveAsync(zoneTransitionPosition,
                         policy.UseMount && policy.UseFlight && Player.Mounted && Player.CanFly, token),
                     $"Could not find path to {zoneTransitionPosition}");
        await WaitUntilAsync(() => Vnavmesh.PathIsRunning.Invoke(), "Wait for pathing to start", token);

        if (policy.UseSprint && !Player.Mounted && Player.DistanceTo(zoneTransitionPosition) >= policy.MinRunDistance) UseSprint();

        await WaitUntilAsync(() => Svc.Condition[ConditionFlag.BetweenAreas], "Wait for area change start", token);
        await Vnavmesh.StopMovementAsync();
        await WaitWhileAsync(() => Svc.Condition[ConditionFlag.BetweenAreas], "Wait for area change end", token);
        await WaitUntilAsync(() => Player.TerritoryId == nextTerritoryId, "Check for right territory", token);
    }

    internal static float HuntScanRadius(bool checkARanks) => checkARanks ? 30f : 70f;

    internal static async Task<bool> RoamUntilTargetNearby(uint territory, List<Vector3> pointList, uint targetNameId,
                                                           bool gotKilledWhileDetour, bool detourForARanks, string searchDescription,
                                                           float stopDistance, CancellationToken token, bool summonChocoboOnArrival = false)
    {
        token.ThrowIfCancellationRequested();
        P!.Navigator.RequireAreaRouting();
        using var scope        = new TaskDescriptionScope("Roam until Target nearby");
        var       path         = Player.TerritoryId == territory ? SortListByDistance(pointList) : new List<Vector3>(pointList);
        uint      killedARanks = 0;
        var       checkARanks  = detourForARanks && !gotKilledWhileDetour;
        await WaitForHuntTravelReady(token);
        bool FoundARank() => checkARanks && Player.TerritoryId == territory && FindNearbyARank() is not null;

        foreach (var point in path)
        {
            token.ThrowIfCancellationRequested();
            var foundARank = FoundARank();
            if (!foundARank && (Player.TerritoryId != territory || Player.DistanceTo(point.ToVector2()) > stopDistance))
            {
                TaskLog.Verbose($"Roaming from {Player.Position} to scan point {point}.");
                using var routeToken = CancellationTokenSource.CreateLinkedTokenSource(token);
                var route = P.Navigator.PathToAreaAsync(territory, point, stopDistance, routeToken.Token);
                try
                {
                    await WaitUntilAsync(() => route.IsCompleted || FoundARank(),
                                         searchDescription, token);
                }
                finally
                {
                    if (!route.IsCompleted) routeToken.Cancel();
                    try { await route; }
                    catch (OperationCanceledException) when (routeToken.IsCancellationRequested) { }
                    catch (InvalidOperationException error) when (!token.IsCancellationRequested)
                    {
                        TaskLog.Warning($"Could not reach the scan area around {point}: {error.Message}");
                    }
                }
                token.ThrowIfCancellationRequested();
                foundARank = FoundARank();
            }

            if (Player.TerritoryId != territory) continue;
            if (summonChocoboOnArrival)
            {
                await CheckChocobo(token);
                summonChocoboOnArrival = false;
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

        ErrorThrowIf(Player.TerritoryId != territory, $"Could not reach hunt territory {territory}.");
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
}
