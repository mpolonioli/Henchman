using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using Henchman.Data;
using Henchman.Generated;
using Henchman.Multiboxing.Command;
using Henchman.Multiboxing.Server;
using Henchman.Multiboxing.Transport;
using Lumina.Excel.Sheets;
using Underlings.GameHelpers;
using Underlings.TaskManager;

namespace Henchman.Features.TestyTrader;

public partial class TestyTrader
{
    internal static Dictionary<uint, int> ServerSideInventory = [];
    internal static Dictionary<uint, uint> ServerSideExactInventory = [];
    internal static int                   ServerSideGil;
    internal static Dictionary<uint, int> ServerSideTradingLog = [];
    internal static uint                  charsTraded;

    private Task? itemSellTask;
    private readonly Dictionary<uint, uint> receivedForStorage = [];

    internal MultiboxServer server;

    internal async Task Server(CancellationToken token = default)
    {
        var listener = TransportFactory.CreateServerListener("TestyTrader", 8);

        server = new MultiboxServer(
                                    "TestyTrader",
                                    8,
                                    async (clientSession, _) =>
                                    {
                                        try
                                        {
                                            await ServerSessionHandler(clientSession, token);
                                        }
                                        catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
                                        {
                                            var message = new TestyTraderMessage
                                            {
                                                Type = TestyTraderMessageType.ServerFailed,
                                                ErrorMessage = ex.Message
                                            };
                                            await MessageHandler.WriteMessageAsync(clientSession.Pipe, CommandType.Feature, message.ToJson(), token);
                                            throw;
                                        }
                                    },
                                    listener,
                                    token);
        try
        {
            await server.StartRoundRobinAsync();
        } finally
        {
            if (itemSellTask != null)
            {
                await itemSellTask;
                itemSellTask = null;
            }

            var result = $"Completed! You traded with {charsTraded} chars:" +
                         Environment.NewLine                                +
                         string.Join(Environment.NewLine, ServerSideTradingLog.Select(kvp => $"{Svc.Data.GetExcelSheet<Item>().GetRow(kvp.Key).Name.ExtractText()}: {kvp.Value:N0}"));
            ServerSideTradingLog = new Dictionary<uint, int>();
            charsTraded          = 0;

            Info(result);
            server.Dispose();
        }
    }

    internal async Task ServerSessionHandler(MultiboxServer.ClientSession client, CancellationToken token = default)
    {
        using var              scope   = new TaskDescriptionScope("Boss Trade Session");
        Dictionary<uint, uint> askDict = [];
        Dictionary<uint, uint> offerDict = [];
        string? tradingWorld = null;

        var statusMessage = new TestyTraderMessage
                            {
                                    Type = TestyTraderMessageType.ServerStatusCheck,
                                    CrystalInventory = TestyTraderTasks.GetCrystalInventory()
                            };

        await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature, statusMessage.ToJson(), token);

        await foreach (var message in client.MessageChannel.Reader.ReadAllAsync(token))
        {
            switch (message.type)
            {
                case CommandType.RPC:
                    var result = await CommandProcessor.HandleRPCAsync(message.data, token);
                    if (result.returnValue is false) return;
                    break;
                case CommandType.Feature:
                {
                    var responseData = message.data.FromJson<TestyTraderMessage>();
                    switch (responseData.Type)
                    {
                        case TestyTraderMessageType.AskList:
                        {
                            if (itemSellTask != null)
                            {
                                await itemSellTask;
                                itemSellTask = null;
                            }

                            askDict = responseData.TradeList;
                            offerDict = responseData.OfferList;
                            TaskLog.Debug($"Client {client.Id} offered {offerDict.Count} item types and requested {askDict.Count}. Checking stock and capacity.");
                            tradingWorld = responseData.TradingWorld;
                            var useRetainers = Configuration!.UseBossRetainers == true;
                            ProcessAskDict(ref askDict, includeRetainers: useRetainers);
                            await RetainerStorage.PrepareAsync(askDict, offerDict, receivedForStorage, Configuration!, token, useRetainers: useRetainers);
                            ProcessAskDict(ref askDict);
                            var tradeDone = askDict.Count == 0;

                            if (tradeDone && responseData.IsTradeDone!.Value)
                            {
                                var finishedMessage = new TestyTraderMessage
                                                      {
                                                              Type = TestyTraderMessageType.ServerFinished
                                                      };
                                await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature, finishedMessage.ToJson(), token);
                                return;
                            }

                            await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature,
                                new TestyTraderMessage { Type = TestyTraderMessageType.TradeProposal, TradeList = askDict }.ToJson(), token);
                            break;
                        }
                        case TestyTraderMessageType.Prepared:
                        {
                            if (Configuration!.MoveBossToHenchman && tradingWorld != null && !tradingWorld.Equals(Player.CurrentWorldName, StringComparison.InvariantCultureIgnoreCase))
                            {
                                var currentPosition = Player.Position;
                                var currentTerritory = Player.TerritoryId;
                                var currentWard = GetOutdoorHousingWard(currentTerritory);
                                await ChangeWorldAsync(tradingWorld, token);
                                if (currentWard > 0)
                                    await P!.Navigator.PathToHousingAsync(currentTerritory, currentPosition, currentWard, token);
                                else
                                    await P!.Navigator.PathToAsync(currentTerritory, currentPosition, token);
                                await Dismount(token);
                            }

                            var ward = GetOutdoorHousingWard(Player.TerritoryId);
                            var destination = ward > 0
                                                      ? CommandEnvelope.Create(nameof(CommandKey.MovementRPC_GoToTradePlayerHousing), [Player.TerritoryId, Player.Position, Player.CurrentWorldName, Player.CID, ward])
                                                      : CommandEnvelope.Create(nameof(CommandKey.MovementRPC_GoToPlayer), [Player.TerritoryId, Player.Position, Player.CurrentWorldName, Player.CID]);
                            await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.RPC, destination, token);
                            break;
                        }
                        case TestyTraderMessageType.Arrived:
                        {
                            var useRetainers = Configuration!.UseBossRetainers == true;
                            RetainerStorage.CheckCapacity(offerDict, Configuration!, useRetainers: useRetainers);
                            RetainerStorage.CheckStock(askDict, Configuration!, useRetainers: useRetainers);
                            var  clientEntityId = responseData.EntityID;
                            uint entityId;
                            unsafe
                            {
                                entityId = Player.BattleChara->EntityId;
                            }

                            var readyMessage = new TestyTraderMessage
                                               {
                                                       Type     = TestyTraderMessageType.ReadyForTrade,
                                                       EntityID = entityId
                                               };
                            await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature, readyMessage.ToJson(), token);

                            await ProcessServerTrade(client, clientEntityId, askDict, receivedForStorage, token);
                            await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature, new TestyTraderMessage
                                                                                                     {
                                                                                                             Type = TestyTraderMessageType.ServerStatusCheck,
                                                                                                             CrystalInventory = TestyTraderTasks.GetCrystalInventory()
                                                                                                     }.ToJson(), token);
                            break;
                        }
                        case TestyTraderMessageType.ClientFinished:
                            if (Configuration!.UseARItemSell)
                                itemSellTask = TryRunAutoRetainerItemSell(token);

                            return;
                    }

                    break;
                }
            }
        }
    }

    internal static async Task ChangeWorldAsync(string world, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (world.Equals(Player.CurrentWorldName, StringComparison.InvariantCultureIgnoreCase)) return;

        ErrorThrowIf(!Lifestream.ChangeWorld.Invoke(world), $"Lifestream rejected the world change to {world}.");
        await WaitUntilAsync(() => Lifestream.IsBusy.Invoke() || world.Equals(Player.CurrentWorldName, StringComparison.InvariantCultureIgnoreCase),
                             $"Waiting for world change to {world} to start", token, TimeSpan.FromSeconds(30));
        await WaitWhileAsync(() => Lifestream.IsBusy.Invoke(), $"Waiting for world change to {world}", token);
        await WaitUntilAsync(() => Player.Available && !Player.IsBusy && IsScreenAndPlayerReady() &&
                                   world.Equals(Player.CurrentWorldName, StringComparison.InvariantCultureIgnoreCase),
                             $"Waiting for arrival on {world}", token, TimeSpan.FromSeconds(30));
    }

    internal static unsafe int GetOutdoorHousingWard(uint territoryId)
    {
        // Match the outdoor districts supported by MTR's PathToHousing route.
        if (territoryId is not (339 or 340 or 341 or 641 or 979)) return 0;
        var housing = HousingManager.Instance();
        var ward = housing == null ? -1 : housing->GetCurrentWard();
        if (ward is < 0 or >= 30)
            throw new InvalidOperationException($"Could not determine the current housing ward in territory {territoryId}.");
        return ward + 1;
    }

    private static async Task TryRunAutoRetainerItemSell(CancellationToken token = default)
    {
        if (SubscriptionManager.IsInitialized(IPCNames.AutoRetainer))
        {
            Svc.Commands.ProcessCommand("/ays itemsell");
            await WaitWhileAsync(() => AutoRetainer.IsBusy.Invoke(), "Waiting for selling all items", token);
            return;
        }

        TaskLog.Verbose("AutoRetainer ItemSell failed or is unavailable. Skipping item sell.");
    }

    internal static async Task ProcessServerTrade(MultiboxServer.ClientSession client, ulong henchmanEID, Dictionary<uint, uint> askDict, Dictionary<uint, uint> receipts, CancellationToken token = default)
    {
        using var scope = new TaskDescriptionScope("Processing Boss Trade");

        try
        {
            await foreach (var message in client.MessageChannel.Reader.ReadAllAsync(token))
            {
                TaskLog.Verbose("Processing message from queue.");
                if (message.type == CommandType.Feature)
                {
                    var data = message.data.FromJson<TestyTraderMessage>();
                    switch (data.Type)
                    {
                        case TestyTraderMessageType.ClientStatusCheck:
                        {
                            var henchmanDone = data.IsTradeDone!.Value;
                            var statusMessage = askDict.Count == 0
                                                        ? new TestyTraderMessage { Type = TestyTraderMessageType.ServerStatusCheck, IsTradeDone = true }
                                                        : new TestyTraderMessage { Type = TestyTraderMessageType.ServerStatusCheck, IsTradeDone = false, TradeList = askDict };

                            await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature, statusMessage.ToJson(), token);
                            if (henchmanDone && askDict.Count == 0)
                                continue;
                            break;
                        }
                        case TestyTraderMessageType.ConfirmTrade:
                            await WaitUntilAsync(() => TestyTraderTasks.ConfirmTrade(), "Waiting to confirm trade", token);
                            await Task.Delay(GeneralDelayMs, token);
                            await MessageHandler.WriteMessageAsync(client.Pipe, CommandType.Feature, new TestyTraderMessage
                                                                                                     {
                                                                                                             Type = TestyTraderMessageType.ConfirmTrade
                                                                                                     }.ToJson(), token);
                            await WaitUntilAsync(() => RegexYesNo(true, Lang.TradeText), "Confirm Trade", token);
                            await WaitUntilAsync(() => !Svc.Condition[ConditionFlag.TradeOpen], "Waiting for Trade to close", token);
                            TestyTraderTasks.CalculateInventoryDifference(ServerSideInventory, ServerSideTradingLog, ServerSideGil, Configuration!.IncludeArmory);
                            TestyTraderTasks.RecordReceipts(receipts, ServerSideExactInventory, ServerSideGil);
                            continue;
                        case TestyTraderMessageType.ClientFinished:
                            charsTraded++;
                            return;
                    }

                    ServerSideInventory = TestyTraderTasks.GetCurrentInventory(Configuration.IncludeArmory);
                    ServerSideExactInventory = TestyTraderTasks.GetCurrentInventoryExact();
                    ServerSideGil       = InventoryHelper.GetInventoryItemCount(1);
                    await WaitUntilAsync(() => Svc.Condition[ConditionFlag.TradeOpen] && TestyTraderTasks.CheckForTradePartner(henchmanEID), "Waiting for correct trade partner", token);
                    await Task.Delay(2 * GeneralDelayMs, token);
                    if (askDict.Count == 0) continue;

                    await TestyTraderTasks.Trade(askDict, Configuration!.IncludeArmory, token);
                }
            }
        }
        catch (Exception e)
        {
            InternalTaskError(e.ToString());
        }
    }

    internal static void ProcessAskDict(ref Dictionary<uint, uint> askDict, bool includeRetainers = false)
    {
        var keysToRemove = new List<uint>();

        foreach (var kvp in askDict)
        {
            var (isHq, baseId) = (kvp.Key >= 1_000_000, kvp.Key % 1_000_000);
            var requestedAmount = kvp.Value;
            var currentAmount   = (uint)InventoryHelper.GetInventoryItemCount(baseId, isHq, Configuration!.IncludeArmory);
            if (includeRetainers && RetainerStorage.Available && Configuration!.GetActivePlan()?.Entries.Any(x => x.Enabled && x.Id == kvp.Key && x.UseRetainer) == true)
            {
                currentAmount = RetainerStorage.LiveCount(kvp.Key);
                currentAmount += (uint)Math.Min(uint.MaxValue - currentAmount, RetainerStorage.StoredCount(kvp.Key));
            }

            if (currentAmount == 0)
                keysToRemove.Add(kvp.Key);
            else if (currentAmount < requestedAmount) askDict[kvp.Key] = currentAmount;
            TaskLog.Verbose($"Current: {currentAmount} | Requested: {requestedAmount}");
        }

        foreach (var key in keysToRemove) askDict.Remove(key);
    }
}
