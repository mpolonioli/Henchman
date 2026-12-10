using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Henchman.Data;
using Henchman.Helpers;
using Henchman.Models;
using Lumina.Excel.Sheets;
using Underlings.GameHelpers;
using Underlings.TaskManager;
using AutoDuty = Underlings.IPC.AutoDuty;

namespace Henchman.Tasks;

internal static class CombatTasks
{
    internal static bool HandlingHaters { get; private set; }

    public static async Task ProcessHuntMarks(List<HuntMark> huntMarks, bool huntLog = false, int currentRank = 0, bool gcLog = false,
                                              CancellationToken token = default, Func<CancellationToken, Task>? onBillMarkCompleted = null)
    {
        TaskLog.Debug("Process Hunt Marks");
        foreach (var mark in huntMarks)
        {
            token.ThrowIfCancellationRequested();

            if (mark.IsDuty) continue;
            if (C.SkipFateMarks && mark.FateId > 0) continue;
            int OpenKills() => huntLog ? mark.GetOpenMonsterNoteKills : mark.GetOpenMobHuntKills;
            var neededKills = OpenKills();
            TaskLog.Debug($"Needed Kills: {neededKills}");
            if (neededKills <= 0) continue;
            P!.Navigator.RequireAreaRouting();

            var         retries              = 0;
            KillResult? killResult           = KillResult.Default;
            var         gotKilledWhileDetour = false;
            mark.IsCurrentTarget = true;
            while (retries < 3 && OpenKills() > 0)
            {
                TaskLog.Debug($"Try: {retries}");
                var regularMark = mark.FateId == 0 && (huntLog || mark.GetMobHuntOrderRow.MobHuntReward.RowId % 4 != 3);
                if (Player.TerritoryId != mark.TerritoryId)
                {
                    if (mark.Positions.Count == 0)
                    {
                        FullError($"HuntMark {mark.Name} has no valid position!");
                        break;
                    }

                    // FATE data and the local ferry and dive checks need the player in the destination zone.
                    if (mark.FateId > 0 || (regularMark && mark.TerritoryId is 137 or 138 or 613))
                    {
                        await WaitForHuntTravelReady(token);
                        if (OpenKills() <= 0) break;
                        if (Player.TerritoryId != mark.TerritoryId &&
                            !await TryReachHuntArea(mark.TerritoryId, mark.Positions[0], 5f, token) &&
                            Player.TerritoryId != mark.TerritoryId)
                            await P.Navigator.PathToTerritoryAsync(mark.TerritoryId, token);
                    }
                }

                var checkChocoboOnArrival = Player.TerritoryId != mark.TerritoryId;
                if (!checkChocoboOnArrival) await CheckChocobo(token);
                if (OpenKills() <= 0) break;

                if (mark.FateId == 0)
                {
                    if (regularMark)
                    {
                        if (mark.Positions.Count > 0)
                        {
                            var distanceOrderedPositions = Player.TerritoryId == mark.TerritoryId
                                ? SortListByDistance([.. mark.Positions])
                                : new List<Vector3>(mark.Positions);

                            for (var i = 0; distanceOrderedPositions.Count > 0 && OpenKills() > 0;)
                            {
                                var markPosition = distanceOrderedPositions[i];
                                TaskLog.Debug($"Trying position {i + 1}/{distanceOrderedPositions.Count} for {mark.Name}");

                                if (mark.TerritoryId == 613)
                                    await CrossRubySeaDomeIfNeeded(markPosition, token);
                                else if (mark.TerritoryId == 138 && !Player.CanFly)
                                {
                                    var island = new Vector2(-300f, 600f);
                                    if (markPosition.ToVector2().IsWithinRadius(island, 300f) &&
                                        !Player.Position.ToVector2().IsWithinRadius(island, 300f))
                                    {
                                        await MoveTo(new Vector3(317f, -36.2f, 351f), token);
                                        await UseFerry(1003584, Lang.SelectStringWarpIsleOfUmbra, Lang.SelectYesnoPassageToIsleOfUmbra, "Isle of Umbra", token);
                                    }
                                }
                                else if (mark.TerritoryId == 137 && !Player.CanFly)
                                {
                                    if (markPosition.X < 200f || markPosition.Z < 57f)
                                    {
                                        if (!IsAetheryteUnlocked(12) && Player.Position.ToVector2() is { X: > 200f, Y: > 57f })
                                        {
                                            await MoveTo(new Vector3(346f, 33f, 93f), token);
                                            await UseFerry(1003588, null, Lang.SelectYesnoPassageToRaincatcherGully, "Raincatcher Gully", token);
                                        }
                                    }
                                    else
                                    {
                                        if (!IsAetheryteUnlocked(11) && (Player.Position.ToVector2() is { X: < 200f } || Player.Position.ToVector2() is { Y: < 57f }))

                                        {
                                            await MoveTo(new Vector3(22, 34f, 225f), token);
                                            await UseFerry(1003589, null, Lang.SelectYesnoPassageToHiddenFalls, "Hidden Falls", token);
                                        }
                                    }
                                }

                                killResult = KillResult.Unreachable;
                                if (await TryReachHuntArea(mark.TerritoryId, markPosition, 5f, token))
                                {
                                    if (checkChocoboOnArrival)
                                    {
                                        await CheckChocobo(token);
                                        checkChocoboOnArrival = false;
                                    }
                                    killResult = await KillCountedHuntMark(mark, huntLog, currentRank, gcLog, token);
                                }
                                if (killResult == KillResult.Unreachable)
                                {
                                    distanceOrderedPositions.RemoveAt(i);
                                    if (i >= distanceOrderedPositions.Count) i = 0;
                                    continue;
                                }

                                if (killResult == KillResult.Success)
                                    break;

                                if (killResult == KillResult.Died)
                                {
                                    retries++;
                                    break;
                                }

                                i++;
                                if (i >= distanceOrderedPositions.Count) i = 0;
                                await Task.Delay(GeneralDelayMs * 2, token);
                            }
                        }
                        else
                            FullError($"HuntMark {mark.Name} has no positions!");

                        if (killResult != KillResult.Died)
                            break;
                    }
                    else if (mark.Positions.Count > 0)
                    {
                        if (!await RoamUntilTargetNearby(mark.TerritoryId, mark.Positions, mark.BNpcNameRowId, gotKilledWhileDetour, C.DetourForARanks,
                                                         $"Searching for B-rank {mark.Name}", HuntScanRadius(C.DetourForARanks && !gotKilledWhileDetour),
                                                         token, checkChocoboOnArrival))
                        {
                            gotKilledWhileDetour = true;
                            retries++;
                            continue;
                        }

                        killResult = await KillCountedHuntMark(mark, huntLog, currentRank, gcLog, token);
                        if (killResult is KillResult.Success or KillResult.Unreachable)
                            break;

                        if (killResult == KillResult.Died) retries++;
                    }
                }
                else
                {
                    await WaitUntilAsync(() => IsFateActive((ushort)mark.FateId, token), $"Checking for Fate {mark.FateId}", token);
                    Vector3 fatePosition;
                    unsafe
                    {
                        fatePosition = FateManager.Instance()->GetFateById((ushort)mark.FateId)->Location;
                    }

                    if (!await TryReachHuntArea(mark.TerritoryId, fatePosition, 20f, token)) break;

                    killResult = await KillCountedHuntMark(mark, huntLog, currentRank, gcLog, token);
                    if (killResult is KillResult.Success or KillResult.Unreachable)
                        break;

                    if (killResult == KillResult.Died) retries++;
                }
            }

            mark.IsCurrentTarget = false;
            if (onBillMarkCompleted is not null && mark.IsMobHuntMarkComplete)
                await onBillMarkCompleted(token);
        }
    }

    private static async Task<bool> TryReachHuntArea(uint territory, Vector3 position, float probeHeight, CancellationToken token)
    {
        await WaitForHuntTravelReady(token);
        P!.Navigator.RequireAreaRouting();
        if (Player.TerritoryId == territory &&
            Vnavmesh.QueryMeshPointOnFloor.Invoke(position with { Y = position.Y + probeHeight }, false, 0.05f) is { } floor &&
            MathF.Abs(floor.Y - position.Y) <= 5f)
            position = floor;

        try
        {
            await P.Navigator.PathToAreaAsync(territory, position, 50f, token, includeHeight: true);
            return true;
        }
        catch (InvalidOperationException error) when (!token.IsCancellationRequested)
        {
            TaskLog.Warning($"Skipping unreachable hunt area at {position}: {error.Message}");
            return false;
        }
    }

    private static async Task CrossRubySeaDomeIfNeeded(Vector3 markPosition, CancellationToken token)
    {
        var domeCenter = new Vector2(175f, 223f);
        var enter = markPosition.ToVector2().IsWithinRadius(domeCenter);
        var outside = new Vector3(197.9f, -158.1f, 112.1f);
        var inside = new Vector3(208.11f, -165.49438f, 126.788f);

        bool IsTransitioning() => Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];

        bool IsInside()
        {
            var position = Player.Position;
            // shortcut: dome and tunnel bounds are approximate, use a subarea ID if one is verified.
            return !Svc.Condition[ConditionFlag.Diving] && position.Y < -140f && position.Z >= 118f &&
                   position.ToVector2().IsWithinRadius(domeCenter, 115f);
        }

        var transitionTimeout = TimeSpan.FromSeconds(20);
        await WaitUntilAsync(() => !IsTransitioning() && Player.Available, "Wait for Ruby Sea area to settle", token, transitionTimeout);
        if (IsInside() == enter) return;

        using var scope = new TaskDescriptionScope(enter ? "Enter the Ruby Sea dome" : "Leave the Ruby Sea dome");
        await MoveToArea(enter ? outside : inside, 1f, token);
        await Vnavmesh.WaitForMovementStopAsync(token);
        token.ThrowIfCancellationRequested();

        List<Vector3> crossing = enter
                ? [new(198.923f, -161.5932f, 115.7771f), inside]
                : [new(203.9f, -160.1f, 121.9f), new(201f, -162f, 118f), outside];
        try
        {
            var policy = P!.Navigator.GetMovementPolicy();
            Vnavmesh.PathMoveTo.Invoke(crossing, Svc.Condition[ConditionFlag.Diving] ||
                (policy.UseMount && policy.UseFlight && Player.Mounted && Player.CanFly));
            await WaitUntilAsync(IsTransitioning, "Wait for Ruby Sea dome crossing", token, TimeSpan.FromSeconds(10));
        }
        finally
        {
            await Vnavmesh.StopMovementAsync();
        }

        await WaitUntilAsync(() => !IsTransitioning() && IsScreenAndPlayerReady() && IsInside() == enter && Vnavmesh.NavIsReady.Invoke(),
                             "Wait for Ruby Sea dome transition to finish", token, transitionTimeout);
    }

    public static async Task ProcessDutyMarks(List<HuntMark> huntMarks, CancellationToken token = default)
    {
        TaskLog.Debug("Process Duty Marks");
        token.ThrowIfCancellationRequested();
        var duties = huntMarks.Select(h => h!.TerritoryId)
                              .Distinct()
                              .ToList();
        foreach (var duty in duties)
        {
            var ADPathAvailable = AutoDuty.ContentHasPath.Invoke(duty);
            var dutyUnlocked    = UIState.IsInstanceContentUnlocked(duty);

            if (dutyUnlocked && ADPathAvailable)
            {
                if (C.SoloUnsyncLogDuty)
                    IPC.AutoDuty.RunDutyUnsync(duty);
                else
                    AutoDuty.RunDutySupport(duty);
                await WaitUntilAsync(() => AutoDuty.IsStopped.Invoke(), "Waiting for Duty to finish", token);
            }
            else if (!dutyUnlocked && ADPathAvailable)
            {
                if (!SubscriptionManager.IsLoaded(IPCNames.Questionable)) FullError($"Questionable not enabled, can't do unlock quest! Skipping duty {duty}!");
                else
                {
                    await UnlockDuty(duty, token);

                    if (C.SoloUnsyncLogDuty)
                        IPC.AutoDuty.RunDutyUnsync(duty);
                    else
                        AutoDuty.RunDutySupport(duty);
                    await WaitUntilAsync(() => AutoDuty.IsStopped.Invoke(), "Waiting for Duty to finish", token);
                }

                huntMarks.ForEach(x => x.IsCurrentTarget = false);
            }
            else
                FullWarning($"There is no AutoDuty Path for Duty {Svc.Data.Excel.GetSheet<TerritoryType>().GetRow(duty).PlaceName.Value.Name.ExtractText()}");
        }
    }

    private static async Task<bool> UnlockDuty(uint dutyId, CancellationToken token = default)
    {
        if (!SubscriptionManager.IsLoaded(IPCNames.Questionable))
        {
            FullError("Questionable not enabled, can't do unlock quest!");
            return false;
        }

        switch (dutyId)
        {
            case 159 when !IsDutyUnlocked(159): // Wanderers Palace
                await Questionable.CompleteQuest(66406, token);
                break;
            case 1245 when !IsDutyUnlocked(1245): // Halatali
                await Questionable.CompleteQuest(66233, token);
                break;
            case 1267 when !IsDutyUnlocked(1267): // Qarn
                await Questionable.CompleteQuest(66300, token);
                break;
            case 1303 when !IsDutyUnlocked(1303): // Cutter's Cry
                await Questionable.CompleteQuest(66457, token);
                break;
            case 1330 when !IsDutyUnlocked(1330): // Dzemael
                if (IsQuestAccepted(66515))
                    AbandonQuest(66515);
                await Questionable.CompleteQuest(66515, token);
                break;
            case 1331 when !IsDutyUnlocked(1331): // Aurum Vale
                if (IsQuestAccepted(66550))
                    AbandonQuest(66550);
                await Questionable.CompleteQuest(66457, token);
                break;
        }

        return true;
    }

    internal static async Task<KillResult> KillHuntMark(HuntMark huntMark, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        using var scope      = new TaskDescriptionScope($"Hunting Mark: {huntMark.Name}");
        if (huntMark.FateId > 0)
        {
            await WaitUntilAsync(() => IsInFate((ushort)huntMark.FateId, token),
                                 $"Wait for Fate {huntMark.Fate.Name.ExtractText()} ({huntMark.FateId}) to spawn", token);
            if (Player.Level > huntMark.Fate.ClassJobLevelMax)
            {
                unsafe
                {
                    FateManager.Instance()->LevelSync();
                }
            }
        }

        if (await GetNearestMobByNameId(huntMark.BNpcNameRowId, true, token) is not { } targetedMark)
            return KillResult.NoSpawns;

        if (!await KillTarget(targetedMark, token))
            return KillResult.Died;

        await Task.Delay(GeneralDelayMs * 2, token);
        if ((await HandleHatersWithResult(token: token)).Died)
            return KillResult.Died;

        return KillResult.Success;
    }

    private static async Task<KillResult> KillCountedHuntMark(HuntMark huntMark, bool huntLog, int currentRank, bool gcLog, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        using var scope      = new TaskDescriptionScope($"Killing Counted Hunt Mark: {huntMark.Name}");
        TaskLog.Verbose($"HuntLog: {huntLog}");
        TaskLog.Verbose($"Open Kills: {(huntLog ? huntMark.GetOpenMonsterNoteKills : huntMark.GetOpenMobHuntKills)}");
        TaskLog.Verbose($"Killing Hunt Mark: {huntMark.Name} ({huntMark.BNpcNameRowId} {huntMark.MobHuntRowId} {huntMark.MobHuntSubRowId} {huntMark.GetCurrentMobHuntKills} {huntMark.GetOpenMobHuntKills})");

        while (huntLog
                       ? huntMark.GetOpenMonsterNoteKills > 0
                       : huntMark.GetOpenMobHuntKills     > 0)
        {
            var openKills = huntLog
                                    ? huntMark.GetOpenMonsterNoteKills
                                    : huntMark.GetOpenMobHuntKills;
            if (huntMark.FateId > 0)
            {
                await WaitUntilAsync(() => IsInFate((ushort)huntMark.FateId, token),
                                     $"Wait for Fate {huntMark.Fate.Name.ExtractText()} ({huntMark.FateId}) to spawn", token);
                if (Player.Level > huntMark.Fate.ClassJobLevelMax)
                {
                    unsafe
                    {
                        FateManager.Instance()->LevelSync();
                    }
                }
            }

            try
            {
                if (await GetNearestMobByNameId(huntMark.BNpcNameRowId, true, token) is not { } targetedMark)
                    return KillResult.NoSpawns;

                if (!await KillTargetInternal(huntMark, targetedMark, true, huntLog, openKills, token: token))
                    return KillResult.Died;
            }
            catch (Vnavmesh.CandidatePathsUnavailableException error)
            {
                token.ThrowIfCancellationRequested();
                TaskLog.Warning($"Skipping the current hunt position for {huntMark.Name}. {error.Message}");
                return KillResult.Unreachable;
            }

            await WaitUntilAsync(() => openKills !=
                                       (huntLog
                                                ? huntMark.GetOpenMonsterNoteKills
                                                : huntMark.GetOpenMobHuntKills), "Wait for kill to register", token);

            TaskLog.Debug($"Mobs to kill left: {(huntLog ? huntMark.GetOpenMonsterNoteKills : huntMark.GetOpenMobHuntKills)}");
            await Task.Delay(GeneralDelayMs * 4, token);
            var haterResult = await HandleHatersWithResult(huntMark.BNpcNameRowId, token);
            if (haterResult.Died) return KillResult.Died;
            if (haterResult.KilledRegistered) await Task.Delay(GeneralDelayMs * 6, token);
            await Task.Delay(GeneralDelayMs * 2, token);

            if (huntLog)
            {
                var checkedRank = gcLog
                                          ? HuntLogHelper.GetGrandCompanyRankInfo()
                                          : HuntLogHelper.GetClassJobRankInfo();
                if (currentRank != checkedRank) break;
            }
        }

        return KillResult.Success;
    }

    internal static Task<bool> KillTarget(IGameObject mob, CancellationToken token = default) => KillTargetInternal(null, mob, false, false, 0, token: token);

    private static async Task<bool> KillTargetInternal(
            HuntMark?         huntMark,
            IGameObject       mob,
            bool              isCountedHuntMark,
            bool              isHuntLog,
            int               openKills,
            bool              logKill = false,
            CancellationToken token   = default)
    {
        token.ThrowIfCancellationRequested();
        var       mobName    = mob.Name.TextValue;
        using var scope      = new TaskDescriptionScope($"Killing Mob: {mobName}");

        if (!mob.IsInAttackRange())
            await MountForMovement(mob.Position, token);
        if (!await ApproachCombatTarget(mob, token)) return false;
        Svc.Targets.Target = mob;
        using var automation = CombatAutomation.Acquire(C.AutoRotationPlugin);
        TaskLog.Debug($"Targeted Hunt Mark: {mobName} ({mob.Position})");

        unsafe
        {
            if (mob.Struct()->FateId > 0 && FateManager.Instance()->CurrentFate != null && !PlayerState.Instance()->IsLevelSynced)
            {
                if (Player.Level > FateManager.Instance()->CurrentFate->MaxLevel)
                    FateManager.Instance()->LevelSync();
            }
        }

        if (isCountedHuntMark && huntMark != null)
        {
            Log.Information("Wait for registered kill or unconscious");
            while (openKills ==
                   (isHuntLog
                            ? huntMark.GetOpenMonsterNoteKills
                            : huntMark.GetOpenMobHuntKills) &&
                   !Svc.Condition[ConditionFlag.Unconscious])
            {
                if (Svc.Targets.Target == null && !mob.IsDead) Svc.Targets.Target = mob;
                if (!mob.IsValid() || mob.IsDead) break;
                await Task.Delay(GeneralDelayMs, token);
            }
            /*await WaitUntilAsync(() => openKills !=
                                       (isHuntLog
                                                ? huntMark.GetOpenMonsterNoteKills
                                                : huntMark.GetOpenMobHuntKills) ||
                                       Svc.Condition[ConditionFlag.Unconscious], "Wait for registered kill or unconscious", token);*/
        }
        else
            await WaitUntilAsync(() => mob.IsDead || Svc.Condition[ConditionFlag.Unconscious], "Wait for kill or unconscious", token);

        if (await HandlePlayerDeath(token)) return false;

        if (logKill) Chat.Info($"Killed mob {mobName}");
        return true;
    }

    internal static async Task<bool> HandlePlayerDeath(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Svc.Condition[ConditionFlag.Unconscious]) return false;

        FullWarning("Player died!");
        await WaitUntilAsync(async () => !Svc.Condition[ConditionFlag.Unconscious] ||
                                        await RegexYesNo(true, Lang.SelectYesNoReturnTo), "Waiting for resurrection yesno", token);
        await WaitWhileAsync(() => Svc.Condition[ConditionFlag.Unconscious], "Waiting for resurrection", token);
        await WaitUntilAsync(() => IsScreenAndPlayerReady(), "Waiting for return to finish", token);
        return true;
    }

    internal static async Task<bool> HandleHaters(uint nameId = 0, CancellationToken token = default)
        => (await HandleHatersWithResult(nameId, token)).KilledRegistered;

    private static async Task<(bool KilledRegistered, bool Died)> HandleHatersWithResult(uint nameId = 0, CancellationToken token = default)
    {
        if (HandlingHaters) return (false, false);
        HandlingHaters = true;
        try
        {
            return await HandleHatersInternal(nameId, token);
        } finally
        {
            HandlingHaters = false;
        }
    }

    private static async Task<(bool KilledRegistered, bool Died)> HandleHatersInternal(uint nameId, CancellationToken token)
    {
        if (await HandlePlayerDeath(token)) return (false, true);

        bool isGrouped;
        var  killedRegistered = false;
        unsafe
        {
            isGrouped = GroupManager.Instance()->MainGroup.MemberCount > 1;
        }

        if (isGrouped)
        {
            PartyMember[] validMembers;
            unsafe
            {
                validMembers = GroupManager.Instance()->MainGroup.PartyMembers.ToArray()
                                                                 .Where(x => x.TerritoryType != 0)
                                                                 .ToArray();
            }

            foreach (var member in validMembers)
            {
                var memberHaters = Svc.Objects.Where(x => x.TargetObject != null && x.TargetObject!.GetContentId() == member.ContentId)
                                      .ToList();
                foreach (var hater in memberHaters)
                {
                    if (hater.IsDead) continue;
                    Svc.Targets.Target = hater;
                    if (!await ApproachCombatTarget(hater, token)) return (killedRegistered, true);
                    using var automation = CombatAutomation.Acquire(C.AutoRotationPlugin);
                    if (!await IsTargetDead(hater, token)) return (killedRegistered, true);
                }
            }
        }

        while (GetHaterCount() > 0 &&
               Svc.Objects.Any(x => GetHaters()
                                   .ToArray()
                                   .Any(h => h.EntityId == x.EntityId && h.Enmity == 100 && Player.DistanceTo(x) <= 15f)))
        {
            var haters = GetHaters()
                   .ToArray();

            var haterArray = Svc.Objects.Where(x =>
                                                       haters.Any(h => h.EntityId == x.EntityId));


            Log.Information(string.Join("\n", haterArray.Select(o => $"[{o.EntityId}] {o.Name} @ {o.Position}")));

            var hater = Svc.Objects.FirstOrDefault(x =>
                                                           haters.Any(h => h.EntityId == x.EntityId) &&
                                                           !x.IsDead                                 &&
                                                           Vector3.Distance(x.Position, Player.Position) <= 15f);

            //var hater = Svc.Objects.FirstOrDefault(x => x.EntityId == GetHaters()[0].EntityId && !x.IsDead);

            if (hater == null) break;

            using var scope = new TaskDescriptionScope($"Killing Hater: {hater.Name}");
            if (hater.IsDead) continue;
            Svc.Targets.Target = hater;
            if (!await ApproachCombatTarget(hater, token)) return (killedRegistered, true);
            using var automation = CombatAutomation.Acquire(C.AutoRotationPlugin);
            if (!await IsTargetDead(hater, token)) return (killedRegistered, true);
            await Task.Delay(GeneralDelayMs * 2, token);
            if (((IBattleNpc)hater).NameId == nameId) killedRegistered = true;
        }

        return (killedRegistered, false);
    }

    internal static async Task CheckChocobo(CancellationToken token = default)
    {
        if (InventoryHelper.GetInventoryItemCount(4868) > 0)
        {
            if (C.UseChocoboInFights && GetChocoboTimeLeft <= 300)
            {
                unsafe
                {
                    if (ActionManager.Instance()->GetActionStatus(ActionType.Item, 4868) != 0) return;
                    ActionManager.Instance()->UseAction(ActionType.Item, 4868, extraParam: 65535);
                }

                await WaitUntilAsync(() => !Svc.Condition[ConditionFlag.Casting], "Waiting for chocobo companion", token);
            }
        }
    }
}
