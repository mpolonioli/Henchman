using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Config;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Henchman.Models;
using Lumina.Excel.Sheets;
using Underlings.IPC.MogVault;
using Underlings.GameHelpers;

namespace Henchman.Features.TestyTrader;

internal static class RetainerStorage
{
    internal static bool Available => P?.Vault is { IsAvailable: true, IsReady: true };

    private static readonly uint[] BellIds = [2000072, 2000401, 2000403, 2000439, 2000441, 2000661, 2001271, 2001358];
    private static readonly string[] RetainerInventoryAddons = ["InventoryRetainer", "InventoryRetainerLarge"];
    private static readonly InventoryType[] Bags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];
    private static readonly InventoryType[] PlayerCrystals = [InventoryType.Crystals];
    private static readonly InventoryType[] RetainerCrystals = [InventoryType.RetainerCrystals];
    private static readonly InventoryType[] RetainerBags = [InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7];
    private const int FreeSlotBuffer = 20;

    internal static long StoredCount(uint itemId)
    {
        var result = P!.Vault.Query(new QueryRequest([itemId % 1_000_000], itemId >= 1_000_000, Player.CID,
            itemId == 1 ? ContainerType.RetainerGil : itemId is >= 2 and <= 19 ? ContainerType.RetainerCrystals : ContainerType.RetainerBag));
        if (result is null || result.Error != null || result.Truncated)
            throw new InvalidOperationException("MogVault retainer inventory is unavailable or incomplete.");
        return result.Locations.Sum(x => x.Quantity);
    }

    private static HashSet<uint> EnabledItems(Configuration config, bool useRetainers) =>
            useRetainers && Available
                ? config.GetActivePlan()?.Entries.Where(x => x.Enabled && x.UseRetainer).Select(x => x.Id).ToHashSet() ?? []
                : [];

    internal static void CheckCapacity(Dictionary<uint, uint> incoming, Configuration config, bool useRetainers = true)
    {
        var enabled = EnabledItems(config, useRetainers);
        EnsureCapacity(incoming, incoming.Keys.Any(enabled.Contains) ? FreeSlotBuffer : 1);
    }

    internal static void CheckStock(Dictionary<uint, uint> outgoing, Configuration config, bool useRetainers = true)
    {
        var enabled = EnabledItems(config, useRetainers);
        foreach (var item in outgoing.Where(x => enabled.Contains(x.Key)))
            if (LiveCount(item.Key) < item.Value)
                throw new InvalidOperationException($"Outgoing item {item.Key} changed after retainer preparation.");
    }

    internal static async Task PrepareAsync(Dictionary<uint, uint> outgoing, Dictionary<uint, uint> incoming,
        Dictionary<uint, uint> receipts, Configuration config, CancellationToken token, bool flush = false, bool useRetainers = true)
    {
        var enabled = EnabledItems(config, useRetainers);
        if (enabled.Count == 0)
        {
            EnsureCapacity(incoming, 1);
            return;
        }
        var shortages = outgoing.Where(x => enabled.Contains(x.Key))
            .Select(x => (x.Key, Quantity: Math.Max(0L, (long)x.Value - LiveCount(x.Key))))
            .Where(x => x.Quantity > 0).ToDictionary(x => x.Key, x => (uint)x.Quantity);
        var toEntrust = new Dictionary<uint, uint>();
        if (flush || BagSlotsAfterReceiving(incoming) is { } bagSlots && bagSlots < FreeSlotBuffer)
            foreach (var receipt in receipts.Where(x => x.Value > 0 && enabled.Contains(x.Key) && x.Key != 1))
                toEntrust[receipt.Key] = (uint)Math.Min(receipt.Value, LiveCount(receipt.Key));
        foreach (var crystal in incoming.Where(x => x.Key is >= 2 and <= 19 && (long)LiveCount(x.Key) + x.Value > 9999))
            if (enabled.Contains(crystal.Key) && receipts.TryGetValue(crystal.Key, out var received) && received > 0)
                toEntrust[crystal.Key] = (uint)Math.Min(received, LiveCount(crystal.Key));
        if ((flush || toEntrust.Count > 0) && receipts.TryGetValue(1u, out var gilReceipt) && gilReceipt > 0 && enabled.Contains(1u))
            toEntrust[1u] = gilReceipt;
        if (receipts.TryGetValue(1, out var gil) && enabled.Contains(1) &&
            (long)LiveCount(1) + incoming.GetValueOrDefault(1u) > 999_999_999)
            toEntrust[1] = gil;

        if (shortages.Count == 0 && toEntrust.Count == 0)
        {
            EnsureCapacity(incoming, incoming.Keys.Any(enabled.Contains) ? FreeSlotBuffer : 1);
            return;
        }

        var territory = Player.TerritoryId;
        var position = Player.Position;
        var ward = TestyTrader.GetOutdoorHousingWard(territory);
        var world = Player.CurrentWorldName;
        var entrusted = toEntrust.ToDictionary(x => x.Key, x => x.Value);
        await TestyTrader.ChangeWorldAsync(Player.HomeWorld.Value.Name.ExtractText(), token);
        try
        {
            await P!.Navigator.PathToNearestEobjAsync(BellIds, token);
            await Dismount(token);
            await WaitUntilAsync(InteractBell, "Open summoning bell", token, TimeSpan.FromSeconds(15));
            await TransferAsync(toEntrust, shortages, config, token);
        }
        finally
        {
            foreach (var item in entrusted)
            {
                var moved = item.Value - toEntrust.GetValueOrDefault(item.Key);
                receipts[item.Key] = receipts.GetValueOrDefault(item.Key) - Math.Min(receipts.GetValueOrDefault(item.Key), moved);
            }
            CloseReadyAddons(["Bank", ..RetainerInventoryAddons, "SelectString", "RetainerList"]);
            await TestyTrader.ChangeWorldAsync(world, token);
            if (ward > 0) await P!.Navigator.PathToHousingAsync(territory, position, ward, token);
            else await P!.Navigator.PathToAsync(territory, position, token);
        }

        foreach (var item in shortages)
            if (LiveCount(item.Key) < outgoing[item.Key])
                throw new InvalidOperationException($"Retainer withdrawal did not supply item {item.Key}.");
        EnsureCapacity(incoming, incoming.Keys.Any(enabled.Contains) ? FreeSlotBuffer : 1);
    }

    private static async Task TransferAsync(Dictionary<uint, uint> entrust, Dictionary<uint, uint> withdraw,
        Configuration config, CancellationToken token)
    {
        var retainerIds = P!.Vault.GetCharacters()?.Characters.FirstOrDefault(x => x.Id == Player.CID)?.Retainers
            .Where(x => !x.Unavailable).Select(x => x.Id).ToArray() ?? [];
        var selected = config.RetainerByCharacter.GetValueOrDefault(Player.CID);
        if (selected != 0) retainerIds = retainerIds.Where(x => x == selected).ToArray();
        if (retainerIds.Length == 0) throw new InvalidOperationException("No available retainer is configured for this character.");
        var free = P.Vault.GetFreeSlots()?.Characters.FirstOrDefault(x => x.CharacterId == Player.CID)?.Retainers;
        retainerIds = retainerIds.OrderByDescending(id => free?.FirstOrDefault(x => x.RetainerId == id)?.Bags ?? -1).ToArray();

        foreach (var retainerId in retainerIds)
        {
            token.ThrowIfCancellationRequested();
            if (entrust.Values.All(x => x == 0) && withdraw.Values.All(x => x == 0)) break;
            await OpenRetainerAsync(retainerId, token);
            try
            {
                if (entrust.TryGetValue(1, out var gilToEntrust) && gilToEntrust > 0)
                {
                    var capacity = 999_999_999u - Math.Min(999_999_999u, RetainerGil());
                    var amount = Math.Min(gilToEntrust, capacity);
                    if (amount > 0) await MoveGilAsync(amount, false, token);
                    entrust[1] -= amount;
                }
                if (withdraw.TryGetValue(1, out var gilToWithdraw) && gilToWithdraw > 0)
                {
                    var available = Math.Min(gilToWithdraw, Math.Min(RetainerGil(), 999_999_999u - Math.Min(999_999_999u, LiveCount(1u))));
                    if (available > 0)
                    {
                        await MoveGilAsync(available, true, token);
                        withdraw[1] -= available;
                    }
                }
                if (entrust.Any(x => x.Key != 1 && x.Value > 0) || withdraw.Any(x => x.Key != 1 && x.Value > 0))
                {
                    await WaitUntilAsync(() => TrySelectSpecificEntry(RetainerMenuText(2378)),
                        "Open retainer items", token, TimeSpan.FromSeconds(15));
                    await WaitUntilAsync(() => RetainerInventoryAddons.Any(AddonReady),
                        "Load retainer inventory", token, TimeSpan.FromSeconds(15));
                    foreach (var item in entrust.Where(x => x.Key != 1 && x.Value > 0).ToArray())
                        entrust[item.Key] -= await MoveItemsAsync(item.Key, item.Value,
                            item.Key is >= 2 and <= 19 ? PlayerCrystals : Bags, true, token);
                    foreach (var item in withdraw.Where(x => x.Key != 1 && x.Value > 0).ToArray())
                        withdraw[item.Key] -= await MoveItemsAsync(item.Key, item.Value,
                            item.Key is >= 2 and <= 19 ? RetainerCrystals : RetainerBags, false, token);
                }
            }
            finally { await CloseActiveRetainerAsync(token); }
        }
        if (entrust.Values.Any(x => x > 0) || withdraw.Values.Any(x => x > 0))
            throw new InvalidOperationException("Configured retainers lack the requested items or free space.");
    }

    private static async Task OpenRetainerAsync(ulong retainerId, CancellationToken token)
    {
        var index = RetainerIndex(retainerId);
        if (index < 0) throw new InvalidOperationException($"Retainer {retainerId} is unavailable.");
        await WaitUntilAsync(() => SelectRetainer(index), "Select retainer", token, TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => ActiveRetainerId() == retainerId && AddonReady("SelectString"),
            "Wait for retainer menu", token, TimeSpan.FromSeconds(15));
    }

    private static async Task<uint> MoveItemsAsync(uint itemId, uint requested, InventoryType[] sources, bool entrust, CancellationToken token)
    {
        var moved = 0u;
        foreach (var source in sources)
        {
            for (var slot = 0; slot < ContainerSize(source) && moved < requested; slot++)
            {
                var current = ReadSlot(source, slot);
                if (current.Id != itemId % 1_000_000 || current.Hq != (itemId >= 1_000_000) || current.Quantity == 0) continue;
                var amount = Math.Min(Math.Min(requested - moved, current.Quantity),
                    DestinationCapacity(itemId, itemId is >= 2 and <= 19
                        ? entrust ? RetainerCrystals : PlayerCrystals
                        : entrust ? RetainerBags : Bags));
                if (amount == 0) return moved;
                var before = LiveCount(itemId);
                unsafe { AgentRetainer.Instance()->HandleCallback((uint)slot, source, default, entrust ? amount == current.Quantity ? 1u : 4u : amount == current.Quantity ? 0u : 3u); }
                if (amount < current.Quantity)
                    await WaitUntilAsync(() => TestyTraderTasks.SetNumericInput(amount), "Set retainer quantity", token, TimeSpan.FromSeconds(10));
                var expected = entrust ? before - amount : before + amount;
                await WaitUntilAsync(() => LiveCount(itemId) == expected, "Verify retainer item transfer", token, TimeSpan.FromSeconds(15));
                moved += amount;
            }
        }
        return moved;
    }

    private static async Task MoveGilAsync(uint amount, bool withdraw, CancellationToken token)
    {
        var text = RetainerMenuText(2379);
        await WaitUntilAsync(() => TrySelectSpecificEntry(text), "Open retainer gil", token, TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => AddonReady("Bank"), "Wait for retainer gil", token, TimeSpan.FromSeconds(15));
        var before = LiveCount(1);
        unsafe
        {
            TryGetAddonByName<AtkUnitBase>("Bank", out var bank);
            if (!withdraw) bank->FireCallback(true, 2, 0);
            bank->FireCallback(true, 3, amount);
            bank->FireCallback(true, 0, 0);
        }
        var expected = withdraw ? before + amount : before - amount;
        await WaitUntilAsync(() => LiveCount(1) == expected, "Verify retainer gil transfer", token, TimeSpan.FromSeconds(15));
        unsafe
        {
            if (TryGetAddonByName<AtkUnitBase>("Bank", out var bank) && IsAddonReady(bank)) bank->Close(true);
        }
        await WaitUntilAsync(() => AddonReady("SelectString"), "Return to retainer menu", token, TimeSpan.FromSeconds(15));
    }

    private static void EnsureCapacity(Dictionary<uint, uint> incoming, int freeSlotMinimum)
    {
        // shortcut: a single client's proposal must fit after one bell visit; add a pause between trade exchanges for larger proposals.
        if (BagSlotsAfterReceiving(incoming) is { } bagSlots && bagSlots < freeSlotMinimum)
            throw new InvalidOperationException($"The next trade would leave fewer than {freeSlotMinimum} free inventory slots.");
        if ((long)LiveCount(1) + incoming.GetValueOrDefault(1u) > 999_999_999)
            throw new InvalidOperationException("The next trade would exceed the gil cap.");
        foreach (var item in incoming.Where(x => x.Key is >= 2 and <= 19))
            if ((long)LiveCount(item.Key) + item.Value > 9999)
                throw new InvalidOperationException($"The next trade would exceed the crystal cap for {item.Key}.");
    }

    private static int? BagSlotsAfterReceiving(Dictionary<uint, uint> incoming)
    {
        if (!incoming.Any(x => x.Key > 19 && x.Value > 0)) return null;

        var armoryFirst = Svc.GameConfig.TryGet(UiConfigOption.ItemNoArmoryMaskOff, out uint armoryDisabled) && armoryDisabled == 0;
        Dictionary<InventoryType, int> armoryFree = [];
        int? bagSlots = null;
        foreach (var item in incoming.Where(x => x.Key > 19 && x.Value > 0))
        {
            var row = Svc.Data.GetExcelSheet<Item>().GetRow(item.Key % 1_000_000);
            var amount = item.Value;
            if (armoryFirst && row.StackSize == 1 && row.EquipSlotCategory.IsValid &&
                ArmorySection(row.EquipSlotCategory.Value) is { } section)
            {
                if (!armoryFree.TryGetValue(section, out var free)) free = FreeSlots(section);
                var placed = Math.Min(amount, (uint)free);
                armoryFree[section] = free - (int)placed;
                amount -= placed;
                if (amount == 0) continue;
            }

            bagSlots ??= Bags.Sum(FreeSlots);
            var capacity = 0L;
            foreach (var bag in Bags)
                for (var slot = 0; slot < ContainerSize(bag); slot++)
                {
                    var current = ReadSlot(bag, slot);
                    if (current.Id == item.Key % 1_000_000 && current.Hq == (item.Key >= 1_000_000))
                        capacity += Math.Max(0, (long)row.StackSize - current.Quantity);
                }
            bagSlots -= AdditionalSlots(amount, capacity, row.StackSize);
        }
        return bagSlots;
    }

    private static InventoryType? ArmorySection(EquipSlotCategory slot) => slot switch
    {
        { MainHand: > 0, OffHand: <= 0 } => InventoryType.ArmoryMainHand,
        { MainHand: <= 0, OffHand: > 0 } => InventoryType.ArmoryOffHand,
        { Head: > 0 } => InventoryType.ArmoryHead,
        { Body: > 0 } => InventoryType.ArmoryBody,
        { Gloves: > 0 } => InventoryType.ArmoryHands,
        { Legs: > 0 } => InventoryType.ArmoryLegs,
        { Feet: > 0 } => InventoryType.ArmoryFeets,
        { Ears: > 0 } => InventoryType.ArmoryEar,
        { Neck: > 0 } => InventoryType.ArmoryNeck,
        { Wrists: > 0 } => InventoryType.ArmoryWrist,
        { FingerL: > 0 } or { FingerR: > 0 } => InventoryType.ArmoryRings,
        { SoulCrystal: > 0 } => InventoryType.ArmorySoulCrystal,
        _ => null
    };

    private static int AdditionalSlots(uint amount, long existingCapacity, uint stackSize)
    {
        if (stackSize == 0) throw new InvalidOperationException("Item has no stack capacity.");
        var extra = Math.Max(0, (long)amount - existingCapacity);
        return (int)((extra + stackSize - 1) / stackSize);
    }

    private static unsafe int FreeSlots(InventoryType type)
    {
        var container = InventoryManager.Instance()->GetInventoryContainer(type);
        if (container == null || !container->IsLoaded) return 0;

        var free = 0;
        for (var slot = 0; slot < container->Size; slot++)
        {
            var item = container->GetInventorySlot(slot);
            if (item != null && item->ItemId == 0) free++;
        }
        return free;
    }

    private static uint DestinationCapacity(uint itemId, InventoryType[] destinations)
    {
        if (itemId is >= 2 and <= 19)
        {
            var current = 0u;
            foreach (var type in destinations)
                for (var slot = 0; slot < ContainerSize(type); slot++)
                {
                    var value = ReadSlot(type, slot);
                    if (value.Id == itemId) current += value.Quantity;
                }
            return 9999u - Math.Min(9999u, current);
        }
        var stackSize = Svc.Data.GetExcelSheet<Item>().GetRow(itemId % 1_000_000).StackSize;
        long capacity = 0;
        foreach (var type in destinations)
            for (var slot = 0; slot < ContainerSize(type); slot++)
            {
                var current = ReadSlot(type, slot);
                if (current.Id == 0) capacity += stackSize;
                else if (current.Id == itemId % 1_000_000 && current.Hq == (itemId >= 1_000_000))
                    capacity += Math.Max(0, (long)stackSize - current.Quantity);
            }
        return (uint)Math.Min(uint.MaxValue, capacity);
    }

    internal static unsafe uint LiveCount(uint id)
    {
        if (id == 1) return InventoryManager.Instance()->GetGil();
        var count = 0u;
        foreach (var type in id is >= 2 and <= 19 ? PlayerCrystals : Bags)
            for (var slot = 0; slot < ContainerSize(type); slot++)
            {
                var current = ReadSlot(type, slot);
                if (current.Id == id % 1_000_000 && current.Hq == (id >= 1_000_000)) count += current.Quantity;
            }
        return count;
    }

    private static unsafe int ContainerSize(InventoryType type)
    {
        var container = InventoryManager.Instance()->GetInventoryContainer(type);
        return container == null ? 0 : container->Size;
    }

    private static unsafe (uint Id, bool Hq, uint Quantity) ReadSlot(InventoryType type, int slot)
    {
        var item = InventoryManager.Instance()->GetInventoryContainer(type)->GetInventorySlot(slot);
        return (item->ItemId, item->IsHighQuality(), (uint)item->Quantity);
    }

    private static unsafe ulong ActiveRetainerId()
    {
        var retainer = RetainerManager.Instance()->GetActiveRetainer();
        return retainer == null ? 0 : retainer->RetainerId;
    }

    private static unsafe uint RetainerGil() => InventoryManager.Instance()->GetRetainerGil();

    private static unsafe int RetainerIndex(ulong id)
    {
        var manager = RetainerManager.Instance();
        for (var i = 0; i < manager->GetRetainerCount(); i++)
            if (manager->Retainers[i].RetainerId == id && manager->Retainers[i].Available) return i;
        return -1;
    }

    private static unsafe bool SelectRetainer(int index)
    {
        if (!TryGetAddonByName<AtkUnitBase>("RetainerList", out var list) || !IsAddonReady(list)) return false;
        if (list->AtkValues[3 + index * 10 + 8].Byte == 0) return false;
        list->FireCallback(true, 2, (uint)index, new AtkValue(), new AtkValue());
        return true;
    }

    private static unsafe bool InteractBell()
    {
        if (Player.CurrentWorld.RowId != Player.HomeWorld.RowId)
            throw new InvalidOperationException("Retainer storage requires the character's home world.");
        if (AddonReady("RetainerList")) return true;
        var bell = GetNearestSummoningBell();
        if (bell == null) return false;
        TargetSystem.Instance()->InteractWithObject(bell.Struct(), false);
        return false;
    }

    private static unsafe void CloseReadyAddons(string[] names)
    {
        foreach (var name in names)
            if (TryGetAddonByName<AtkUnitBase>(name, out var addon) && IsAddonReady(addon))
                addon->FireCallback(true, -1);
    }

    private static string RetainerMenuText(uint rowId) =>
        Svc.Data.GetExcelSheet<Addon>().GetRow(rowId).Text.ExtractText().Split('(')[0].Trim();

    private static async Task CloseActiveRetainerAsync(CancellationToken token)
    {
        CloseReadyAddons(RetainerInventoryAddons);
        await WaitUntilAsync(() => AddonReady("SelectString"), "Return to retainer menu", token, TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => TrySelectSpecificEntry(Svc.Data.GetExcelSheet<Addon>().GetRow(2383).Text.ExtractText()),
            "Leave retainer", token, TimeSpan.FromSeconds(15));
        await WaitUntilAsync(() => AddonReady("RetainerList"), "Return to retainer list", token, TimeSpan.FromSeconds(15));
    }
}
