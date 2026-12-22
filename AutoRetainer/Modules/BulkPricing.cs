using AutoRetainer.Internal;
using AutoRetainer.Scheduler.Handlers;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using ECommons.UIHelpers.AddonMasterImplementations;
using ECommons.UIHelpers.AtkReaderImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AutoRetainer.Modules;

internal static unsafe class BulkPricing
{
    internal static IMarketBoard Board;
    private enum Phase { Idle, Select, Menu, List, Context, Editor, Compare, Results, Decide, Submit, Verify, Leave }
    private static Phase phase;
    internal static bool Running => phase != Phase.Idle;
    private static bool preview = true;
    private static int limit = 20;
    private static readonly Queue<string> names = new();
    private static HashSet<ulong> ours;
    private static string name;
    private static ulong character;
    private static long due, deadline, nextSearch;
    private static int row, count, price, target, checkedCount, changes;
    private readonly record struct Listing(int Slot, uint Id, bool Hq, int Quantity);
    private static Listing listing;
    private static nint editor;
    private static readonly object gate = new();
    private static bool waiting;
    private static int? request;
    private static long lowest, lastPacket;
    private static readonly HashSet<(uint Item, int Request)> seen = new();

    private static bool Busy => IPC.Suppressed || MultiMode.Enabled || SchedulerMain.PluginEnabled || P.TaskManager.IsBusy;
    internal static void Controls()
    {
        if(Running) return;
        ImGui.Checkbox("Preview only", ref preview);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(130);
        ImGui.SliderInt("Max drop (%)", ref limit, 1, 100);
        limit = Math.Clamp(limit, 1, 100);
        ImGui.SameLine();
        if(Busy) ImGuiEx.Text("Pause AutoRetainer and MultiMode to reprice");
        else if(ImGui.Button(preview ? "Preview Undercut All" : "Undercut All (-1 gil)")) Start();
    }

    private static void Start()
    {
        if(!GameRetainerManager.Ready || !Player.IsInHomeWorld || Busy)
        { Svc.Chat.Print("[Undercut All] Wait for the home-world retainer list and pause automation."); return; }
        var roster = GameRetainerManager.Retainers;
        ours = C.OfflineData.SelectMany(x => x.RetainerData).Select(x => x.RetainerID).ToHashSet();
        names.Clear();
        foreach(var r in roster)
        {
            ours.Add(r.RetainerID);
            if(r.Handle.Available && r.MarkerItemCount > 0) names.Enqueue(r.Name);
        }
        checkedCount = changes = 0;
        character = Svc.ClientState.LocalContentId;
        seen.Clear();
        Move(Phase.Select);
        Board.OfferingsReceived += Receive;
        Svc.PluginInterface.UiBuilder.Draw += Progress;
    }

    private static void Progress()
    {
        if(ImGui.Begin("AutoRetainer | Undercut All", ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGuiEx.Text($"{(preview ? "Preview" : "Live")}  {name}  {phase}  |  {checkedCount} reviewed, {changes} changes");
            if(ImGui.Button("Stop after current action")) Finish("Stopped");
        }
        ImGui.End();
    }

    internal static void Stop()
    {
        if(!Running) return;
        lock(gate) waiting = false;
        phase = Phase.Idle;
        Board.OfferingsReceived -= Receive;
        Svc.PluginInterface.UiBuilder.Draw -= Progress;
        preview = true;
    }

    private static void Finish(string reason)
    {
        var kind = preview ? "proposed" : "confirmed";
        Stop();
        Svc.Chat.Print($"[Undercut All] {reason}. {checkedCount} reviewed, {changes} {kind}. Check any open dialog.");
    }

    private static void Move(Phase p, int delay = 400)
    {
        phase = p;
        due = Environment.TickCount64 + delay;
        deadline = due + 18000;
    }

    private static AtkUnitBase* Ui(string key)
        => TryGetAddonByName<AtkUnitBase>(key, out var a) && IsAddonReady(a) ? a : null;

    private static int wrongItem, repeated, otherQuality, own, invalidOffer;
    private static string ItemLabel()
    {
        var label = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRow(listing.Id).Name.ToString();
        return $"{label} {(listing.Hq ? "HQ" : "NQ")}";
    }

    private static string Decision()
    {
        var prefix = $"mine {price:N0}";
        if(!request.HasValue)
        {
            if(repeated > 0) return $"{prefix} | skipped: repeated request for this item";
            if(wrongItem > 0) return $"{prefix} | skipped: response item ID mismatch";
            return $"{prefix} | skipped: no matching offers received before timeout";
        }
        if(lowest == long.MaxValue)
            return $"{prefix} | skipped: no eligible competitor (own {own}, other quality {otherQuality}, invalid {invalidOffer})";
        prefix += $" | competitor {lowest:N0}";
        if(lowest <= 1) return $"{prefix} | skipped: 1 gil minimum";
        if(price < lowest) return $"{prefix} | skipped: already cheaper";
        if(target == 0) return $"{prefix} | skipped: {lowest - 1:N0} exceeds {limit}% drop limit";
        return $"{prefix} | {(preview ? "preview" : "submitting")} {target:N0} gil";
    }

    private static void Receive(IMarketBoardCurrentOfferings batch)
    {
        lock(gate)
        {
            if(!waiting || batch.ItemListings.Count == 0) return;
            if(batch.ItemListings.Any(x => x.ItemId != listing.Id)) { wrongItem++; return; }
            if(seen.Contains((listing.Id, batch.RequestId))) { repeated++; return; }
            if(request.HasValue && request != batch.RequestId) return;
            request = batch.RequestId;
            lastPacket = Environment.TickCount64;
            foreach(var x in batch.ItemListings)
            {
                if(x.IsHq != listing.Hq) { otherQuality++; continue; }
                if(x.RetainerId == 0 || x.PricePerUnit <= 0) { invalidOffer++; continue; }
                if(ours.Contains(x.RetainerId)) { own++; continue; }
                lowest = Math.Min(lowest, (long)x.PricePerUnit);
            }
        }
    }

    private static int ListedPrice(AgentRetainer* agent)
    {
        var digits = new string(agent->SellListEntries[row].UnitPriceText.ToString().Where(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, out var actual) ? actual : 0;
    }

    private static Listing ReadRow(AgentRetainer* agent)
    {
        if(agent == null || agent->SellListEntryCount != count || row < 0 || row >= agent->SellListEntries.Length)
            throw new InvalidOperationException("Sale list changed");
        ref var entry = ref agent->SellListEntries[row];
        if(entry.InventorySlot >= 20) throw new InvalidOperationException("Invalid slot");
        var item = InventoryManager.Instance()->GetInventorySlot(InventoryType.RetainerMarket, entry.InventorySlot);
        if(item == null || item->ItemId == 0 || item->ItemId != entry.ItemId % 1000000 || item->Quantity != entry.Quantity)
            throw new InvalidOperationException("Inventory changed");
        return new(entry.InventorySlot, item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), item->Quantity);
    }

    internal static void Tick()
    {
        try
        {
            if(Busy || !Svc.Condition[ConditionFlag.OccupiedSummoningBell] || character != Svc.ClientState.LocalContentId)
                Finish("Bell or automation state changed");
            else if(Environment.TickCount64 > deadline) Finish($"Timeout during {phase}");
            else if(Environment.TickCount64 >= due) Advance();
        }
        catch(Exception ex) { Finish($"{phase} stopped • {ex.Message}"); }
    }

    private static void Advance()
    {
        var now = Environment.TickCount64;
        var talk = Ui("Talk");
        if((phase is Phase.Select or Phase.Menu) && talk != null)
        {
            new AddonMaster.Talk((nint)talk).Click();
            due = now + 350;
            return;
        }
        if(phase == Phase.Select)
        {
            if(Ui("RetainerList") == null) return;
            if(names.Count == 0) { Finish("Complete"); return; }
            name = names.Peek();
            if(RetainerListHandlers.SelectRetainerByName(name) == true)
            {
                names.Dequeue();
                Move(Phase.Menu);
            }
            return;
        }
        if(!Utils.TryGetCurrentRetainer(out var active)) return;
        if(active != name) { Finish("Unexpected retainer"); return; }
        var menu = Ui("SelectString");
        if(phase == Phase.Menu)
        {
            if(menu == null) return;
            var entries = new AddonMaster.SelectString(menu).Entries;
            if(entries.Count() < 3) { Finish("Unexpected retainer menu"); return; }
            entries[2].Select();
            row = count = -1;
            Move(Phase.List, 1000);
            return;
        }
        if(phase == Phase.Leave)
        {
            if(menu != null && RetainerHandlers.SelectQuit() == true) Move(Phase.Select);
            return;
        }
        var list = Ui("RetainerSellList");
        var agent = AgentRetainer.Instance();
        if(agent == null) return;
        if(phase == Phase.List)
        {
            if(list == null || Ui("RetainerSell") != null || Ui("ContextMenu") != null) return;
            if(count < 0)
            {
                count = agent->SellListEntryCount;
                if(count is < 1 or > 20) { count = -1; return; }
                row = count - 1;
            }
            if(row < 0) { list->Close(true); Move(Phase.Leave); return; }
            listing = ReadRow(agent);
            Callback.Fire(list, true, 0, row, 1);
            Move(Phase.Context);
            return;
        }
        if(phase == Phase.Context)
        {
            var ctx = Ui("ContextMenu");
            if(ctx == null) return;
            var adjust = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRow(959).Text.ToString();
            var first = new ReaderContextMenu(ctx).Entries.Select(x => x.Name).FirstOrDefault();
            if(string.IsNullOrWhiteSpace(adjust) || first != adjust)
            {
                ctx->Close(true);
                Svc.Chat.Print($"[Undercut All] {name} row {row+1} has no recognized Adjust Price action. Skipped.");
                row--;
                Move(Phase.List);
                return;
            }
            Callback.Fire(ctx, true, 0, 0, 0, 0, 0);
            Move(Phase.Editor);
            return;
        }
        var sell = (AddonRetainerSell*)Ui("RetainerSell");
        if(phase == Phase.Verify)
        {
            if(sell != null || list == null) return;
            if(ReadRow(agent) != listing) { Finish("Listing changed after submission"); return; }
            var actual = ListedPrice(agent);
            if(actual != target) return;
            changes++;
            Svc.Chat.Print($"[Undercut All] {name} | {ItemLabel()} | list now shows {actual:N0} gil");
            row--;
            Move(Phase.List);
            return;
        }
        if(sell == null || sell->AskingPrice == null || sell->ItemName == null) return;
        if(agent->SellItemInventoryType != InventoryType.RetainerMarket || agent->SellItemInventorySlot != listing.Slot ||
           ReadRow(agent) != listing || (phase != Phase.Editor && editor != (nint)sell))
        { Finish("Sale dialog changed"); return; }
        var value = checked((int)sell->AskingPrice->Value);
        if(phase == Phase.Editor)
        {
            if(value <= 0 || value != ListedPrice(agent)) return;
            price = value;
            editor = (nint)sell;
            Move(Phase.Compare, (int)Math.Max(500L, nextSearch - now));
            return;
        }
        if(value != (phase == Phase.Submit ? target : price)) { Finish("Price changed"); return; }
        var results = Ui("ItemSearchResult");
        switch(phase)
        {
            case Phase.Compare:
                if(results != null) { Finish("Market search already active"); return; }
                lock(gate)
                {
                    wrongItem = repeated = otherQuality = own = invalidOffer = 0;
                    waiting = true;
                    request = null;
                    lowest = long.MaxValue;
                    lastPacket = now;
                }
                nextSearch = now + 4000;
                Move(Phase.Results, 1500);
                Callback.Fire(&sell->AtkUnitBase, true, 4);
                break;
            case Phase.Results:
                if(results == null) return;
                lock(gate)
                {
                    if(now - lastPacket < (request.HasValue ? 1300 : 6500)) return;
                    waiting = false;
                    if(request.HasValue) seen.Add((listing.Id, request.Value));
                    target = MarketRule.Target(price, lowest, limit);
                }
                results->Close(true);
                Move(Phase.Decide);
                break;
            case Phase.Decide:
                if(results != null) return;
                checkedCount++;
                Svc.Chat.Print($"[Undercut All{(preview ? " preview" : "")}] {name} | {ItemLabel()} | {Decision()}");
                if(preview || target == 0)
                {
                    if(target > 0) changes++;
                    Callback.Fire(&sell->AtkUnitBase, true, 1);
                    row--;
                    Move(Phase.List, 650);
                }
                else
                {
                    sell->AskingPrice->SetValue(target);
                    Move(Phase.Submit, 250);
                }
                break;
            case Phase.Submit:
                if(ListedPrice(agent) != price || results != null || MarketRule.Target(price, lowest, limit) != target || target <= 0)
                { Finish("Recheck failed"); return; }
                Callback.Fire(&sell->AtkUnitBase, true, 0);
                Move(Phase.Verify, 800);
                break;
        }
    }
}
