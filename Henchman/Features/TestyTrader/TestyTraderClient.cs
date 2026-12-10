using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Henchman.Data;
using Henchman.Generated;
using Henchman.Models;
using Henchman.Multiboxing.Client;
using Henchman.Multiboxing.Command;
using Henchman.Multiboxing.Transport;
using Lumina.Excel.Sheets;
using Underlings.GameHelpers;
using Underlings.TaskManager;
using Module = Underlings.Modules.Module;

namespace Henchman.Features.TestyTrader;

public partial class TestyTrader : Module
{
    public enum TestyTraderMessageType : ushort
    {
        Arrived,
        ReadyForTrade,
        AskList,
        ClientStatusCheck,
        ServerStatusCheck,
        ConfirmTrade,
        ClientFinished,
        ServerFinished,
        TradeProposal,
        Prepared,
        ServerFailed
    }

    private readonly Cached<List<OfflineCharacterData>> charactersCache = new(
                                                                              () => AutoRetainer.GetRegisteredCIDs.Invoke([])
                                                                                                .Select(cid => AutoRetainer.GetOfflineCharacterData.Invoke(cid))
                                                                                                .ToList(),
                                                                              TimeSpan.FromMilliseconds(500));

    internal       MultiboxClient client;
    private static Configuration? Configuration => GetFeatureConfig<TestyTraderUI, Configuration>();

    internal async Task Client(CancellationToken token = default)
    {
        var characters = GetEnabledCharacters(Configuration!);
        var connection = TransportFactory.CreateClientConnection("TestyTrader");

        client = new MultiboxClient(connection, (stream, incomingMessageQueue, _) => ClientSessionHandler(stream, incomingMessageQueue, token), characters, token);


        try
        {
            await client.StartAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
        {
            Svc.Chat.PrintError($"[TestyTrader] {ex.Message}");
            throw;
        }
    }

    internal List<MultiboxClient.CharacterData> GetEnabledCharacters(Configuration configuration, IReadOnlyList<OfflineCharacterData>? roster = null) =>
            configuration.TestyTraderARSupport && SubscriptionManager.IsInitialized(IPCNames.AutoRetainer)
                ? (roster ?? GetCurrentARCharacterData()).Where(x => configuration.EnableCharacterForTrade.GetValueOrDefault(x.CID))
                                             .Select(c => new MultiboxClient.CharacterData(c.Name, c.World)).ToList()
                : configuration.TestyTraderImportedCharacters.Where(x => x.Enabled)
                               .Select(c => new MultiboxClient.CharacterData(c.Name, Svc.Data.GetExcelSheet<World>().GetRow(c.WorldId).Name.ExtractText()))
                               .ToList();

    internal async Task ClientSessionHandler(Stream serverSession, Channel<(CommandType type, string data)> incomingChannel, CancellationToken token = default)
    {
        using var              scope     = new TaskDescriptionScope("Henchman Trade Session");
        var                    pipe      = serverSession;
        Dictionary<uint, uint> tradeDict = [];
        Dictionary<uint, uint> askDict   = [];
        Dictionary<uint, uint> receipts  = [];
        Dictionary<uint, uint> incomingProposal = [];
        var                    done      = false;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var message = await incomingChannel.Reader.ReadAsync(token);
                switch (message.type)
                {
                    case CommandType.Feature:
                        TaskLog.Verbose("Got Feature request");
                        var responseData = message.data.FromJson<TestyTraderMessage>();
                        TaskLog.Verbose($"Got {responseData.Type.ToString()}");
                        if (responseData.Type == TestyTraderMessageType.ServerStatusCheck)
                        {
                            // TODO: FIX THIS! This is a quick hack because I designed this crap without thinking about cases like when you use AskUntil for gil and then teleport at the end... also AskFor has no tracking so it would loop endlessly
                            if (done)
                            {
                                TaskLog.Debug("Trades done");
                                var finishedMessage = new TestyTraderMessage
                                                      {
                                                              Type = TestyTraderMessageType.ClientFinished
                                                      };
                                await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, finishedMessage.ToJson(), token);
                                return;
                            }

                            GetTradingDictionaries(out tradeDict, out askDict);
                            TestyTraderTasks.LimitCrystalsToReceiverSpace(tradeDict, responseData.CrystalInventory);
                            TestyTraderTasks.LimitCrystalsToReceiverSpace(askDict, TestyTraderTasks.GetCrystalInventory());
                            await RetainerStorage.PrepareAsync(tradeDict, [], receipts, Configuration!, token);
                            TaskLog.Debug($"Trade plan after crystal limits and retainer preparation. " +
                                          $"Offering ({tradeDict.Count}): [{string.Join(", ", tradeDict)}]. " +
                                          $"Requesting ({askDict.Count}): [{string.Join(", ", askDict)}].");
                            var tradeDone = tradeDict.Count == 0;
                            var askDone   = askDict.Count   == 0;

                            if (!askDone || !tradeDone)
                            {
                                TaskLog.Verbose("Trades open");
                                var askListMessage = new TestyTraderMessage
                                                     {
                                                             Type         = TestyTraderMessageType.AskList,
                                                             TradeList    = askDict,
                                                             OfferList    = tradeDict,
                                                             IsTradeDone  = tradeDone,
                                                             TradingWorld = Player.CurrentWorldName
                                                     };

                                await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, askListMessage.ToJson(), token);
                                TaskLog.Verbose("askList sent");
                            }
                            else
                            {
                                TaskLog.Debug("Trades done");
                                var finishedMessage = new TestyTraderMessage
                                                      {
                                                              Type = TestyTraderMessageType.ClientFinished
                                                      };
                                await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, finishedMessage.ToJson(), token);
                                TaskLog.Verbose("finished sent");
                                return;
                            }

                            break;
                        }

                        if (responseData.Type == TestyTraderMessageType.ReadyForTrade)
                        {
                            RetainerStorage.CheckCapacity(incomingProposal, Configuration!);
                            RetainerStorage.CheckStock(tradeDict, Configuration!);
                            var bossEID = responseData.EntityID;
                            var before = TestyTraderTasks.GetCurrentInventoryExact();
                            var oldGil = InventoryHelper.GetInventoryItemCount(1);
                            await ProcessClientTrade(pipe, incomingChannel, bossEID, tradeDict, askDict, token);
                            TestyTraderTasks.RecordReceipts(receipts, before, oldGil);
                            await RetainerStorage.PrepareAsync([], [], receipts, Configuration!, token, flush: true);
                            done = true;
                            break;
                        }

                        if (responseData.Type == TestyTraderMessageType.TradeProposal)
                        {
                            incomingProposal = responseData.TradeList;
                            await RetainerStorage.PrepareAsync([], incomingProposal, receipts, Configuration!, token);
                            await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature,
                                new TestyTraderMessage { Type = TestyTraderMessageType.Prepared }.ToJson(), token);
                            break;
                        }

                        if (responseData.Type == TestyTraderMessageType.ServerFinished)
                            return;
                        if (responseData.Type == TestyTraderMessageType.ServerFailed)
                            throw new InvalidOperationException($"Boss stopped the trade. {responseData.ErrorMessage}");
                        break;
                    case CommandType.RPC:
                        if (tradeDict.Count == 0 && askDict.Count == 0)
                        {
                            var finishedMessage = new TestyTraderMessage
                                                  {
                                                          Type = TestyTraderMessageType.ClientFinished
                                                  };
                            await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, finishedMessage.ToJson(), token);
                            TaskLog.Debug("No items to trade!");
                            return;
                        }

                        var envelope = message.data.FromJson<CommandEnvelope>();
                        if (envelope.Key != nameof(CommandKey.MovementRPC_GoToPlayer) &&
                            envelope.Key != nameof(CommandKey.MovementRPC_GoToTradePlayerHousing))
                            throw new InvalidOperationException($"Unexpected RPC {envelope.Key} received!");
                        var tradeRpc = envelope.Key == nameof(CommandKey.MovementRPC_GoToPlayer)
                                               ? new CommandEnvelope { Key = nameof(CommandKey.MovementRPC_GoToTradePlayer), Args = envelope.Args }
                                               : envelope;
                        var result = await CommandProcessor.HandleRPCAsync(tradeRpc.ToJson(), token);
                        if (result.returnValue is false) return;

                        uint entityId;
                        unsafe
                        {
                            entityId = Player.BattleChara->EntityId;
                        }

                        var arrivedMessage = new TestyTraderMessage
                                             {
                                                     Type     = TestyTraderMessageType.Arrived,
                                                     EntityID = entityId
                                             };
                        await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, arrivedMessage.ToJson(), token);

                        break;
                }
            }
            catch (ChannelClosedException ex) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException("The connection to the Boss closed before the trade finished. Check the Boss log for details.", ex);
            }
        }
    }

    internal static async Task ProcessClientTrade(Stream pipe, Channel<(CommandType type, string data)> incomingChannel, uint bossEID, Dictionary<uint, uint> tradeDict, Dictionary<uint, uint> askDict, CancellationToken token = default)
    {
        using var scope = new TaskDescriptionScope("Processing Henchman Trade");

        TaskLog.Verbose($"Cached BossEID: {bossEID}");
        var bossFound = Svc.Objects.OfType<IPlayerCharacter>()
                           .TryGetFirst(x => x.EntityId == bossEID, out _);

        if (!bossFound)
        {
            FullError("Boss not found!");
            var finishedMessage = new TestyTraderMessage
                                  {
                                          Type = TestyTraderMessageType.ClientFinished
                                  };

            await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, finishedMessage.ToJson(), token);
            return;
        }

        var statusCheckMessage = new TestyTraderMessage
                                 {
                                         Type        = TestyTraderMessageType.ClientStatusCheck,
                                         IsTradeDone = tradeDict.Count == 0
                                 };

        await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, statusCheckMessage.ToJson(), token);

        await foreach (var message in incomingChannel.Reader.ReadAllAsync(token))
        {
            TaskLog.Verbose("Processing message from queue.");
            if (message.type == CommandType.Feature)
            {
                var statusData = message.data.FromJson<TestyTraderMessage>();
                switch (statusData.Type)
                {
                    case TestyTraderMessageType.ServerFailed:
                        throw new InvalidOperationException($"Boss stopped the trade. {statusData.ErrorMessage}");
                    case TestyTraderMessageType.ServerStatusCheck:
                    {
                        var serverDone = statusData.IsTradeDone;
                        TaskLog.Verbose($"TradeDict: {tradeDict.Count} | Server done: {(serverDone.HasValue ? serverDone.Value : "No Value")}");
                        switch (tradeDict.Count)
                        {
                            case 0 when serverDone!.Value:
                                var finishedMessage = new TestyTraderMessage
                                                      {
                                                              Type = TestyTraderMessageType.ClientFinished
                                                      };

                                await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, finishedMessage.ToJson(), token);
                                await Lifestream.LifestreamReturn(C.ReturnTo, C.ReturnOnceDone, token);
                                return;
                            case 0 when !serverDone.Value:
                                await WaitUntilAsync(() => TestyTraderTasks.OpenTrade(bossEID, token), "Opening Trade", token);
                                await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, new TestyTraderMessage
                                                                                                  {
                                                                                                          Type = TestyTraderMessageType.ConfirmTrade
                                                                                                  }.ToJson(), token);
                                break;
                            case > 0:
                                await WaitUntilAsync(() => TestyTraderTasks.OpenTrade(bossEID, token), "Opening Trade", token);
                                TaskLog.Verbose($"Sent Trade Request with {tradeDict.Count.ToString()} open items to hand in!");
                                await TestyTraderTasks.Trade(tradeDict, Configuration!.IncludeArmory, token);
                                await Task.Delay(GeneralDelayMs, token);
                                await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, new TestyTraderMessage
                                                                                                  {
                                                                                                          Type = TestyTraderMessageType.ConfirmTrade
                                                                                                  }.ToJson(), token);
                                break;
                        }

                        break;
                    }
                    case TestyTraderMessageType.ConfirmTrade:
                        await WaitUntilAsync(() => TestyTraderTasks.CheckForTradeConfirmation(), "Waiting for Boss to finish", token);
                        await WaitUntilAsync(() => TestyTraderTasks.ConfirmTrade(), "Waiting to confirm trade", token);
                        await WaitUntilAsync(() => RegexYesNo(true, Lang.TradeText), "Confirm Trade", token);
                        await MessageHandler.WriteMessageAsync(pipe, CommandType.Feature, new TestyTraderMessage
                                                                                          {
                                                                                                  Type        = TestyTraderMessageType.ClientStatusCheck,
                                                                                                  IsTradeDone = tradeDict.Count == 0
                                                                                          }.ToJson(), token);
                        break;
                }
            }
        }
    }

    private static void GetTradingDictionaries(out Dictionary<uint, uint> tradeList, out Dictionary<uint, uint> askList)
    {
        tradeList = [];
        askList   = [];

        var activePlan = Configuration!.GetActivePlan();
        if (activePlan == null)
        {
            TaskLog.Debug("No active trade plan.");
            return;
        }

        TaskLog.Debug($"Active trade plan has {activePlan.Entries.Count(entry => entry.Enabled)} enabled rows out of {activePlan.Entries.Count}.");

        foreach (var entry in activePlan.Entries)
        {
            if (!entry.Enabled)
                continue;
            var (isHq, baseId) = (entry.Id >= 1_000_000, entry.Id % 1_000_000);
            switch (entry.Mode)
            {
                case TradeMode.Give:
                {
                    var possibleAmount = InventoryHelper.GetInventoryItemCount(baseId, isHq, Configuration.IncludeArmory);
                    if (entry.UseRetainer && RetainerStorage.Available)
                    {
                        possibleAmount = (int)RetainerStorage.LiveCount(entry.Id);
                        possibleAmount += (int)Math.Min(int.MaxValue - possibleAmount, RetainerStorage.StoredCount(entry.Id));
                    }
                    var offer = possibleAmount == 0 || entry.Amount == 0 ? 0u : (uint)Math.Min(possibleAmount, entry.Amount);
                    TaskLog.Debug($"Give item {entry.Id}: requested={entry.Amount}, available={possibleAmount}, offer={offer}.");
                    if (offer > 0) tradeList.Add(entry.Id, offer);
                    break;
                }
                case TradeMode.Keep:
                {
                    var possibleAmount = InventoryHelper.GetInventoryItemCount(baseId, isHq, Configuration.IncludeArmory);
                    var offer = possibleAmount > entry.Amount ? (uint)(possibleAmount - entry.Amount) : 0u;
                    TaskLog.Debug($"Keep item {entry.Id}: reserve={entry.Amount}, available={possibleAmount}, offer={offer}.");
                    if (offer > 0) tradeList.Add(entry.Id, offer);
                    break;
                }
                case TradeMode.AskUntil:
                {
                    var currentAmount = InventoryHelper.GetInventoryItemCount(baseId, isHq, Configuration.IncludeArmory);
                    if (currentAmount >= entry.Amount || entry.Amount == 0) continue;
                    askList.Add(entry.Id, entry.Amount - (uint)currentAmount);
                    break;
                }
                case TradeMode.AskFor:
                {
                    askList.Add(entry.Id, entry.Amount);
                    break;
                }
                case TradeMode.PARLevel:
                {
                    var currentAmount = InventoryHelper.GetInventoryItemCount(baseId, isHq, Configuration.IncludeArmory);
                    if (currentAmount == entry.Amount) continue;
                    if (currentAmount      > entry.Amount) tradeList.Add(entry.Id, (uint)currentAmount - entry.Amount);
                    else if (currentAmount < entry.Amount) askList.Add(entry.Id, entry.Amount          - (uint)currentAmount);
                    break;
                }
            }
        }
    }

    internal List<OfflineCharacterData> GetCurrentARCharacterData() => charactersCache.Value;

    public record TestyTraderMessage
    {
        public uint                   EntityID     { get; init; }
        public bool?                  IsTradeDone  { get; init; }
        public Dictionary<uint, uint> TradeList    { get; init; }
        public Dictionary<uint, uint> OfferList    { get; init; } = [];
        public Dictionary<uint, int>  CrystalInventory { get; init; } = [];
        public TestyTraderMessageType Type         { get; init; }
        public string?                TradingWorld { get; init; }
        public string?                ErrorMessage { get; init; }
    }
}
