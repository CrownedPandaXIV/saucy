using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using ECommons.ImGuiMethods;
using Lumina.Excel.Sheets;
using Saucy.ChocoboRacing;
using Saucy.Resources.Games;
using System;
using System.Collections.Generic;

namespace Saucy;

public partial class PluginUI
{
    private static readonly ChocoboRaceRoulette[] RaceRoulettes =
    [
        ChocoboRaceRoulette.RandomNpc,
        ChocoboRaceRoulette.SagoliiRoadNpc,
        ChocoboRaceRoulette.CostaDelSolNpc,
        ChocoboRaceRoulette.TranquilPathsNpc,
        ChocoboRaceRoulette.Random,
        ChocoboRaceRoulette.SagoliiRoad,
        ChocoboRaceRoulette.CostaDelSol,
        ChocoboRaceRoulette.TranquilPaths,
    ];

    private static readonly (uint Id, bool Header)[] RaceItemLayout =
    [
        (0, true), (1, false), (2, false), (3, false), (4, false),
        (1, true), (5, false), (6, false), (7, false), (11, false),
        (2, true), (8, false), (9, false), (10, false),
    ];

    private static ChocoboRacingSettings RaceCfg => C.ChocoboRacing;

    private static void DrawChocoboPanel() =>
        ImGuiEx.EzTabBar("###Chocobo",
            ($"{GamesStrings.Racing}###SaucyChocoboRacing", DrawChocoboRacingPanel, null, false),
            ($"{GamesStrings.Breeding}###SaucyChocoboBreeding", DrawChocoboBreedingPanel, null, false));

    private static void DrawChocoboRacingPanel()
    {
        SaucyTheme.DrawCard(GamesStrings.Options, null, DrawChocoboRacingOptions);
        SaucyTheme.DrawCard(GamesStrings.RaceSettings, null, DrawChocoboRaceSettings);
        SaucyTheme.DrawCard(GamesStrings.Pacing, null, DrawChocoboRacePacing);
        SaucyTheme.DrawCard(GamesStrings.Items, null, DrawChocoboRaceItems);
        SaucyTheme.DrawCard(GamesStrings.Abilities, null, DrawChocoboRaceAbilities);
        SaucyTheme.DrawCard("Racing tweaks", null, DrawChocoboRaceTweaks);
        if (C.ShowDebugUi)
        {
            SaucyTheme.DrawCard("Debug", null, DrawChocoboRaceDebug);
        }
    }

    private static void DrawChocoboRaceDebug()
    {
        var overlay = RaceCfg.ShowSteeringOverlay;
        if (ImGui.Checkbox("Show steering overlay###SaucyRaceSteeringOverlay", ref overlay))
        {
            RaceCfg.ShowSteeringOverlay = overlay;
            C.Save();
        }

        ImGuiComponents.HelpMarker("Draws the lanes ahead, where the steering is heading, where the chocobo would stop if it let go now, and the panel or box it has picked. Only while the debug UI is on.");
    }

    private static string RouletteName(ChocoboRaceRoulette roulette) =>
        Svc.Data.GetExcelSheet<ContentRoulette>().GetRowOrDefault((uint)roulette)?.Name.ToString() is { Length: > 0 } name
            ? name
            : roulette.ToString();

    private static void DrawChocoboRacingOptions()
    {
        Widgets.ComboRow(GamesStrings.Track, RouletteName(RaceCfg.Roulette), static () =>
        {
            foreach (var roulette in RaceRoulettes)
            {
                if (ImGui.Selectable(RouletteName(roulette), roulette == RaceCfg.Roulette))
                {
                    RaceCfg.Roulette = roulette;
                    C.Save();
                }
            }
        });

        var count = Math.Max(1, RaceCfg.RaceCount);
        if (Widgets.NumberRow(GamesStrings.RacesToRun, ref count, 1, GoldSaucerRunSettingsUi.MaxCount))
        {
            RaceCfg.RaceCount = count;
            C.Save();
        }

        var winsOnly = RaceCfg.WinsOnly;
        if (Widgets.SwitchRow(GamesStrings.CountWinsOnly, ref winsOnly))
        {
            RaceCfg.WinsOnly = winsOnly;
            C.Save();
        }

        if (!ChocoboRacingSession.IsEnabled)
        {
            return;
        }

        ImGui.TextDisabled(Loc.T(ChocoboRacingSession.Status));
        ImGui.TextDisabled(RaceCfg.RankGoal > 0
            ? Loc.Format(GamesStrings.RaceUntilRankX, RaceCfg.RankGoal)
            : Loc.Format(RaceCfg.WinsOnly ? GamesStrings.WinsLeftThisSessionX : GamesStrings.RacesLeftThisSessionX, ChocoboRacingSession.RemainingRaces));
        if (ChocoboRaceDriver.IsPausedForManualInput)
        {
            SaucyTheme.TextWarning(Loc.Format(GamesStrings.ManualInputDetectedControlPausedX, ChocoboRaceDriver.ManualPauseSecondsLeft));
        }
    }

    private static void DrawChocoboRaceSettings()
    {
        var ping = RaceCfg.PingCorrection;
        var pingLabel = ping switch
        {
            0 => GamesStrings.Low,
            1 => GamesStrings.Medium,
            2 => GamesStrings.High,
            3 => "Starlink",
            4 => "ISS",
            5 => "Voyager 1",
            _ => ping.ToString()
        };
        if (Widgets.NumberRow(GamesStrings.LatencyCompensation, ref ping, 0, 5, format: pingLabel, help: GamesStrings.LatencyCompensationHelp))
        {
            RaceCfg.PingCorrection = ping;
            C.Save();
        }

        var cooldown = RaceCfg.CooldownSeconds;
        if (Widgets.NumberRow(GamesStrings.CooldownBetweenRacesSeconds, ref cooldown, 1, 60))
        {
            RaceCfg.CooldownSeconds = cooldown;
            C.Save();
        }

        var freeLane = RaceCfg.FreeLane;
        if (Widgets.SwitchRow(GamesStrings.NoPreferredLane, ref freeLane))
        {
            RaceCfg.FreeLane = freeLane;
            C.Save();
        }

        if (RaceCfg.FreeLane)
        {
            return;
        }

        var min = RaceCfg.PreferredLaneMin;
        var max = RaceCfg.PreferredLaneMax;
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("###SaucyRaceLaneMin", ref min, 1, 8))
        {
            RaceCfg.PreferredLaneMin = Math.Min(min, RaceCfg.PreferredLaneMax);
            C.Save();
        }

        ImGui.SameLine();
        ImGui.TextUnformatted("-");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt($"{GamesStrings.PreferredLanes}###SaucyRaceLaneMax", ref max, 1, 8))
        {
            RaceCfg.PreferredLaneMax = Math.Max(max, RaceCfg.PreferredLaneMin);
            C.Save();
        }

        Widgets.HelpMarker(GamesStrings.SaucyTriesToStayInOrBetweenTheseLanes);

    }

    private static void DrawChocoboRaceTweaks()
    {
        var alwaysAccelerate = RaceCfg.AlwaysAccelerate;
        if (Widgets.SwitchRow("Always accelerate", ref alwaysAccelerate,
                "Accelerate the whole race instead of pacing stamina. Coasting saves some stamina but costs more time than it saves. Turn off to use the pacing settings below."))
        {
            RaceCfg.AlwaysAccelerate = alwaysAccelerate;
            C.Save();
        }

        var plannedCorners = RaceCfg.PlannedCorners;
        if (Widgets.SwitchRow("Planned corners", ref plannedCorners,
                "With no preferred lane: move to the inside of each corner before it starts and hold it through the corner. Panels, coffers, hazards and racers still come first."))
        {
            RaceCfg.PlannedCorners = plannedCorners;
            C.Save();
        }

        var clearItemSlot = RaceCfg.ClearItemSlot;
        if (Widgets.SwitchRow("Keep the item slot free", ref clearItemSlot,
                "Use Choco Potions and Stamina Tablets at once, and use whatever item is held before reaching a treasure coffer, since a coffer gives nothing while an item is held."))
        {
            RaceCfg.ClearItemSlot = clearItemSlot;
            C.Save();
        }

        var saveEsuna = RaceCfg.SaveEsuna;
        if (Widgets.SwitchRow("Save Choco Esuna", ref saveEsuna,
                "Use Choco Esuna on Lamed or Heavy, or on Distracted when holding an item near a coffer, instead of on the first enfeeblement (such as Frenzied)."))
        {
            RaceCfg.SaveEsuna = saveEsuna;
            C.Save();
        }

        var carefulWhenNarrow = RaceCfg.CarefulWhenNarrow;
        if (Widgets.SwitchRow("Careful on narrow stretches", ref carefulWhenNarrow,
                "Where the track is under 6 yalms wide, such as the pier at the end of Costa del Sol, don't pass racers and stay a lane away from the walls, except to reach a panel or coffer in an edge lane. Dodging still works."))
        {
            RaceCfg.CarefulWhenNarrow = carefulWhenNarrow;
            C.Save();
        }

        var dodgeCaltrops = RaceCfg.DodgeCaltrops;
        if (Widgets.SwitchRow("Dodge caltrops", ref dodgeCaltrops,
                "When a racer within 8 yalms uses a Briar Caltrop, move across the track away from them until the ring is gone. The ring follows that racer for about 3 seconds after a 3 second wind-up and drains the stamina of everyone within about 5 yalms. Racers ahead who are pulling away are ignored, and so are narrow stretches, where the ring covers the whole track. Dodging purple and red panels and hazards still comes first."))
        {
            RaceCfg.DodgeCaltrops = dodgeCaltrops;
            C.Save();
        }
    }

    private static void DrawChocoboRacePacing()
    {
        var finalSprint = RaceCfg.FinalSprintPercent;
        if (Widgets.NumberRow(GamesStrings.FinalSprintFrom, ref finalSprint, 0, 100, format: "%d%%", help: GamesStrings.FinalSprintFromHelp))
        {
            RaceCfg.FinalSprintPercent = finalSprint;
            C.Save();
        }
    }

    private static void DrawChocoboRaceAbilities()
    {
        var useAbilities = RaceCfg.UseAbilities;
        if (Widgets.SwitchRow(GamesStrings.UseAbilities, ref useAbilities, GamesStrings.SaucyUsesTheEnabledAbilitiesWhenTheyHelp))
        {
            RaceCfg.UseAbilities = useAbilities;
            C.Save();
        }

        if (!RaceCfg.UseAbilities)
        {
            return;
        }

        using var table = ImRaii.Table("###SaucyRaceAbilities", 3);
        if (!table)
        {
            return;
        }

        foreach (var (name, ids, description) in abilityFamilies ??= BuildAbilityFamilies())
        {
            ImGui.TableNextColumn();
            var enabled = !ids.Exists(RaceCfg.ExcludedAbilities.Contains);
            if (ImGui.Checkbox($"{name}###SaucyRaceAbility{ids[0]}", ref enabled))
            {
                RaceCfg.ExcludedAbilities.RemoveAll(ids.Contains);
                if (!enabled)
                {
                    RaceCfg.ExcludedAbilities.AddRange(ids);
                }

                C.Save();
            }

            if (description.Length > 0 && ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(description);
            }
        }
    }

    private static List<(string Name, List<uint> Ids, string Description)>? abilityFamilies;

    private static List<(string Name, List<uint> Ids, string Description)> BuildAbilityFamilies()
    {
        var families = new List<(string Name, List<uint> Ids, string Description)>();
        foreach (var row in Svc.Data.GetExcelSheet<ChocoboRaceAbility>())
        {
            var name = row.Name.ToString();
            if (name.Length == 0 || !ChocoboRaceTrack.IsActiveAbility(row.RowId))
            {
                continue;
            }

            if (families.Count > 0 && name.StartsWith(families[^1].Name, StringComparison.Ordinal))
            {
                families[^1].Ids.Add(row.RowId);
            }
            else
            {
                families.Add((name, [row.RowId], row.Description.ToString()));
            }
        }

        return families;
    }

    private static void DrawChocoboRaceItems()
    {
        SaucyTheme.TextDisabledWrapped(GamesStrings.SaucyUsesTheEnabledItemsWhenTheyHelp);
        var sheet = Svc.Data.GetExcelSheet<ChocoboRaceItem>();
        using var table = ImRaii.Table("###SaucyRaceItems", 3);
        if (!table)
        {
            return;
        }

        foreach (var (id, header) in RaceItemLayout)
        {
            if (header)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Spacing();
                ImGui.TextColored(SaucyTheme.SectionTitle, id switch
                {
                    0 => GamesStrings.SelfBuffs,
                    1 => GamesStrings.OffensiveItems,
                    _ => GamesStrings.RareItems
                });
                ImGui.TableNextRow();
                continue;
            }

            ImGui.TableNextColumn();
            var row = sheet.GetRowOrDefault(id);
            var name = row?.Name.ToString() is { Length: > 0 } n ? n : id.ToString();
            var enabled = !RaceCfg.ExcludedItems.Contains(id);
            if (ImGui.Checkbox($"{name}###SaucyRaceItem{id}", ref enabled))
            {
                if (enabled)
                {
                    RaceCfg.ExcludedItems.Remove(id);
                }
                else
                {
                    RaceCfg.ExcludedItems.Add(id);
                }

                C.Save();
            }

            if (row?.Description.ToString() is { Length: > 0 } description && ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(description);
            }
        }
    }
}
