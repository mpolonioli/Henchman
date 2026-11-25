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
        token.ThrowIfCancellationRequested();
        foreach (var territory in ARankPositions)
        {
            TaskLog.Verbose($"Looking for A-Rank in: {territory.Key} - {Svc.Data.GetExcelSheet<TerritoryType>().GetRow(territory.Key).PlaceName.Value.Name.ExtractText()}");
            if (Player.TerritoryId != territory.Key)
            {
                await TravelToTerritory(territory.Key, territory.Value[0], token);
            }

            await RoamUntilTargetNearby(territory.Value, int.MaxValue, false, true, "Scanning for A-Ranks", 50f, token);
        }

        Chat.Info("Completed all selected mob A-Rank territories!");
        await Lifestream.LifestreamReturn(C.ReturnTo, C.ReturnOnceDone, token);
    }

    private static async Task FarmBRank(HuntMark huntMark, CancellationToken token = default)
    {
        var retries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ErrorThrowIf(retries == 3, "Emergency Stop. Player already died three times");

            TaskLog.Debug($"Try: {retries}");
            if (Player.TerritoryId != huntMark.TerritoryId)
            {
                if (!huntMark.Positions.TryGetFirst(out var markPosition))
                {
                    FullError($"HuntMark {huntMark.Name} has no valid position!");
                    break;
                }

                await TravelToTerritory(huntMark.TerritoryId, markPosition, token);
            }

            if (!await RoamUntilTargetNearby(huntMark.Positions, huntMark.BNpcNameRowId, false, C.DetourForARanks,
                                             $"Searching for B-rank {huntMark.Name}", token: token))
            {
                retries++;
                continue;
            }

            var killResult = await KillHuntMark(huntMark, token);

            if (killResult == KillResult.Died) retries++;
        }
    }
}
