using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.SubKinds;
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
        if (token.IsCancellationRequested) return false;
        using var scope = new TaskDescriptionScope($"RPC: Trade rendezvous ({territoryId} | {position})");
        if (!await ChangeWorldIfNeeded(world, token)) return false;

        if (ward > 0)
            await P!.Navigator.PathToHousingAsync(territoryId, position, ward, token);
        else
            await P!.Navigator.PathToAsync(territoryId, position, token);
        IPlayerCharacter? boss = null;
        await WaitUntilAsync(() => (boss = Svc.Objects.OfType<IPlayerCharacter>()
                                                   .FirstOrDefault(x => x.GetContentId() == CID)) != null,
                             "Wait for trade partner", token, TimeSpan.FromSeconds(20));
        if (Player.DistanceTo(boss!.Position) >= 2f)
            await MoveCloseToPlayer(boss.Position, CID, token);
        await Dismount(token);
        return true;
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
