using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Henchman.Features.TestyTrader;
using Henchman.Multiboxing.Command;
using Underlings.GameHelpers;
using Underlings.TaskManager;

namespace Henchman.Multiboxing.RPC;

[CommandGroup]
internal static class MovementRPC
{
    [Command]
    internal static async Task<bool> GoToPlayer(uint territoryId, Vector3 position, string world, ulong CID, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return false;
        using var scope = new TaskDescriptionScope($"RPC: GoTo ({territoryId} | {position})");

        if (!await ChangeWorldIfNeeded(world, token)) return false;

        if (Player.TerritoryId != territoryId)
            await P!.Navigator.PathToAsync(territoryId, position, token);
        await MoveCloseToPlayer(position, CID, token);
        return true;
    }

    [Command]
    internal static async Task<bool> GoToTradePlayer(uint territoryId, Vector3 position, string world, ulong CID, CancellationToken token = default)
        => await GoToTradePlayerCore(territoryId, position, world, CID, 0, token);

    [Command]
    internal static async Task<bool> GoToTradePlayerHousing(uint territoryId, Vector3 position, string world, ulong CID, int ward, CancellationToken token = default)
        => await GoToTradePlayerCore(territoryId, position, world, CID, ward, token);

    private static async Task<bool> GoToTradePlayerCore(uint territoryId, Vector3 position, string world, ulong CID, int ward, CancellationToken token)
    {
        const float tradeDistance = 2f;
        if (token.IsCancellationRequested) return false;
        using var scope = new TaskDescriptionScope($"RPC: Trade rendezvous ({territoryId} | {position})");
        if (!await ChangeWorldIfNeeded(world, token)) return false;

        if (ward > 0 && (Player.TerritoryId != territoryId || TestyTrader.GetOutdoorHousingWard(territoryId) != ward))
            await P!.Navigator.PathToHousingAsync(territoryId, position, ward, token);
        else
            await P!.Navigator.PathToAreaAsync(territoryId, position, tradeDistance, token, includeHeight: true);

        IPlayerCharacter? boss = null;
        await WaitUntilAsync(() => (boss = Svc.Objects.OfType<IPlayerCharacter>()
                                                   .FirstOrDefault(x => x.GetContentId() == CID)) != null,
                             "Wait for trade partner", token, TimeSpan.FromSeconds(20));
        if (Player.DistanceTo(boss!.Position) > tradeDistance)
            await MoveCloseToPlayer(boss.Position, CID, token);
        await Dismount(token);
        await MakeRoomForTrade(territoryId, boss, tradeDistance, token);
        return true;
    }

    private static async Task MakeRoomForTrade(uint territoryId, IPlayerCharacter boss, float tradeDistance, CancellationToken token)
    {
        const float minimumSpacing = 1f;
        const float stopTolerance = 0.4f;
        if (Player.DistanceTo(boss.Position) >= minimumSpacing) return;

        Vector3[] directions = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ];
        foreach (var direction in directions)
        {
            var position = boss.Position + direction * (tradeDistance - stopTolerance);
            try
            {
                await P!.Navigator.PathToAreaAsync(territoryId, position, stopTolerance, token, includeHeight: true);
                if (Player.DistanceTo(boss.Position) >= minimumSpacing) return;
            }
            catch (InvalidOperationException) when (!token.IsCancellationRequested)
            {
                // Try another side when the nearby ground is blocked.
            }
        }

        TaskLog.Warning($"Could not leave space beside {boss.Name} for the trade.");
    }

    private static async Task<bool> ChangeWorldIfNeeded(string world, CancellationToken token)
    {
        if (Player.CurrentWorldName != world)
        {
            if (Lifestream.ChangeWorld.Invoke(world, false))
            {
                await WaitPulseConditionAsync(() => Lifestream.IsBusy.Invoke(), "Waiting for World change", token);
                await WaitUntilAsync(() => Player.Available && !Player.IsBusy && IsScreenAndPlayerReady(),
                                      "Waiting for world change to settle", token);
            }
            else
                return false;
        }

        return true;
    }
}
