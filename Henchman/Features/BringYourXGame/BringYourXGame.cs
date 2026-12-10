using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Henchman.Models;
using Lumina.Excel.Sheets;
using Underlings.GameHelpers;
using Underlings.TaskManager;
using Module = Underlings.Modules.Module;

namespace Henchman.Features.BringYourXGame;

public class BringYourXGame : Module
{
    private static Configuration? Configuration => GetFeatureConfig<BringYourXGameUI, Configuration>();

    public void RunTask(bool runA)
    {
        if (!IsCombat(Player.ClassJob.RowId))
        {
            Chat.Warning("You do not have equipped a combat class!");
            return;
        }

        if (!AutoRotation.CheckForAvailability(C.AutoRotationPlugin)) return;

        TryStartTask(runA
                             ? new TaskRecord(StartA, "Bring Your A/B Game", onDone: CleanupCombatAutomation, onAbort: CleanupCombatAutomation)
                             : new TaskRecord(StartB, "Bring Your A/B Game", onDone: CleanupCombatAutomation, onAbort: CleanupCombatAutomation));
    }

    internal async Task StartA(CancellationToken token = default)
    {
        var aggregatedPositions = BRanks
                                 .Where(x => Svc.Data.GetExcelSheet<TerritoryType>()
                                                .GetRow(x.TerritoryId)
                                                .ExVersion.Value.RowId <=
                                             2)
                                 .GroupBy(x => x.TerritoryId)
                                 .Where(x => Configuration.EnabledTerritoriesForARank.Contains(x.Key))
                                 .ToDictionary(
                                               group => group.Key,
                                               group => group.SelectMany(h => h.Positions)
                                                             .ToList()
                                              );

        await FarmARank(aggregatedPositions, token);
    }

    internal async Task StartB(CancellationToken token = default)
    {
        if (Configuration.BRankToFarm > 0 && GetBRank(Configuration.BRankToFarm) is { } huntMark)
            await FarmBRank(huntMark, token);
        else
            FullError("No valid B-Rank to farm picked!");
    }

    private static async Task FarmARank(Dictionary<uint, List<Vector3>> ARankPositions, CancellationToken token = default)
    {
        const float scanRadius = 50f;
        token.ThrowIfCancellationRequested();
        P!.Navigator.RequireAreaRouting();
        foreach (var territory in ARankPositions)
        {
            TaskLog.Verbose($"Looking for A-Rank in: {territory.Key} - {Svc.Data.GetExcelSheet<TerritoryType>().GetRow(territory.Key).PlaceName.Value.Name.ExtractText()}");
            if (territory.Value.Count > 0)
                await RoamUntilTargetNearby(territory.Key, territory.Value, int.MaxValue, false, true, "Scanning for A-Ranks", scanRadius, token);
        }

        Chat.Info("Completed all selected mob A-Rank territories!");
        await Lifestream.LifestreamReturn(C.ReturnTo, C.ReturnOnceDone, token);
    }

    private static async Task FarmBRank(HuntMark huntMark, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        P!.Navigator.RequireAreaRouting();
        var retries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ErrorThrowIf(retries == 3, "Emergency Stop. Player already died three times");

            TaskLog.Debug($"Try: {retries}");
            var detourForARanks = C.DetourForARanks;
            var scanRadius = HuntScanRadius(detourForARanks);
            if (huntMark.Positions.Count == 0)
            {
                FullError($"HuntMark {huntMark.Name} has no valid position!");
                break;
            }

            if (!await RoamUntilTargetNearby(huntMark.TerritoryId, huntMark.Positions, huntMark.BNpcNameRowId, false, detourForARanks,
                                             $"Searching for B-rank {huntMark.Name}", scanRadius, token))
            {
                retries++;
                continue;
            }

            var killResult = await KillHuntMark(huntMark, token);

            if (killResult == KillResult.Died) retries++;
        }
    }
}
