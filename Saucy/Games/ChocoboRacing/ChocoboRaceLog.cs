using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.GameHelpers;
using ECommons.Schedulers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using Saucy.ChocoboBreeding;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Saucy.ChocoboRacing;

internal static unsafe class ChocoboRaceLog
{
    private const int AfterRaceMs = 20000;
    private const float RacerRange = 15f;  // yalms: other racers logged with their statuses, to find what hits this one
    private const float ObjectRange = 12f; // yalms: any other object logged, such as a Briar Caltrop's ring

    private static readonly StringBuilder Lines = new();
    private static (bool Left, bool Right, int Turn) lastTurn;
    private static string? savedPath; // the log is saved when the chocobo finishes, and the results added later

    public static void RequestChocobo()
    {
        if (C.ShowDebugUi)
        {
            RaceChocobo.RequestIfMissing();
        }
    }

    public static void Reset()
    {
        Lines.Clear();
        ChocoboRaceDriver.Used.Clear();
        ChocoboRaceDriver.Passed.Clear();
        ChocoboRaceDriver.Jumps.Clear();
        lastTurn = default;
        savedPath = null;
    }

    public static void Record()
    {
        if (!C.ShowDebugUi || !ChocoboRaceReader.TryGetDirector(out var director) ||
            !ChocoboRaceReader.TryGetLocalRacer(out var racer))
        {
            return;
        }

        // Saved at the finish line, so the race is kept even if Saucy is stopped before the results.
        if (racer.HasFinished)
        {
            if (Lines.Length > 0 && savedPath == null)
            {
                savedPath = Save();
            }

            return;
        }

        if (director->State != RaceChocoboDirector.RaceState.Racing)
        {
            return;
        }

        // Extra rows on turn changes, to time the server's response.
        var turn = (director->IsTurningLeft, director->IsTurningRight, (int)racer.Turn);
        var turnChanged = turn != lastTurn;
        lastTurn = turn;
        if (!EzThrottler.Throttle("Saucy.ChocoboRacing.Log", 200) && !turnChanged)
        {
            return;
        }

        if (Lines.Length == 0)
        {
            var cfg = C.ChocoboRacing;
            Lines.AppendLine(Invariant($"# race {Svc.ClientState.TerritoryType} duty {GameMain.Instance()->CurrentContentFinderConditionId} track {cfg.Roulette} rankGoal {cfg.RankGoal}"));
            Lines.AppendLine(Invariant($"# settings sprintFrom={cfg.FinalSprintPercent} freeLane={cfg.FreeLane} lanes={cfg.PreferredLaneMin}-{cfg.PreferredLaneMax} ping={cfg.PingCorrection}"));
            Lines.AppendLine(Invariant($"# tweaks alwaysAccelerate={cfg.AlwaysAccelerate} plannedCorners={cfg.PlannedCorners} clearItemSlot={cfg.ClearItemSlot} saveEsuna={cfg.SaveEsuna} carefulWhenNarrow={cfg.CarefulWhenNarrow} dodgeCaltrops={cfg.DodgeCaltrops} useAbilities={cfg.UseAbilities}"));
            Lines.AppendLine("# racers: index:distance:statuses:stamina:gap:lane (gap along the track, negative when behind; lane from 0)");
            Lines.AppendLine("# blocker: index:gap:closing, the nearest racer ahead in this lane and how fast this chocobo gains on it (yalms/s); P once it is being passed");
            Lines.AppendLine("# used: items and abilities Saucy used since the last row; item(coffer) is an item used to free the slot for a chest");
            Lines.AppendLine("# lateral: position across the track in lanes from 0; sliding: still drifting sideways after a turn");
            Lines.AppendLine("# jump: want:distance when Saucy decides to jump for a floating coffer (straight-line yalms), sent when the jump goes to the game");
            Lines.AppendLine("# pickup: baseId:distance:height:air of the panel or coffer being gone for (height above the chocobo; air 1 when counted as floating); passed: baseId:closest:lateral:target:height once passed (closest across the ground in yalms, lateral and target in lanes at that moment, height of the pickup above the chocobo then)");
            Lines.AppendLine("# dodge: panel:dodge:gap:apart of the purple or red panel or hazard being dodged (where across the track it and the dodge lane are, in lanes; how far ahead it is along the track and how far the dodge lane is from it across the track, in yalms)");
            Lines.AppendLine("# before " + DescribeChocobo());
            Lines.AppendLine("time,progress,stamina,place,lane,hud,statuses,accelerating,left,right,serverTurn,braking,item,x,y,z,target,stopsAt,reason,near,racers,objects,speed,width,blocker,used,lateral,sliding,pickup,passed,jump,dodge");
        }

        var near = string.Join(' ', Svc.Objects
            .Where(o => (o.ObjectKind == ObjectKind.EventObj && Player.DistanceTo(o) < 4f) || (ChocoboRaceTrack.IsHazard(o) && Player.DistanceTo(o) < 8f))
            .Select(o => o.ObjectKind == ObjectKind.EventObj ? $"{o.BaseId}" : $"npc{((IBattleNpc)o).NameId}"));
        // Other racers close by: index:distance:statuses:stamina:gap:lane.
        var hasLanes = ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out var lanes);
        var ownLane = ChocoboRaceDriver.CurrentLane;
        var mine = hasLanes && ownLane >= 0 && ownLane < lanes.Count ? ChocoboRaceTrack.GetDistanceAlong(lanes[ownLane], racer.Position) : float.NaN;
        string Gap(Vector3 position) => float.IsNaN(mine) ? "" : Invariant($"{ChocoboRaceTrack.GetDistanceAlong(lanes[ownLane], position) - mine:F1}");
        string Lane(Vector3 position) => hasLanes ? $"{ChocoboRaceTrack.GetClosestLaneIndex(lanes, position, out _)}" : "";
        var racers = new StringBuilder();
        for (var i = 0; i < director->RacerCount; i++)
        {
            if (i == director->LocalRacerIndex)
            {
                continue;
            }

            ref var other = ref director->Racers[i];
            var distance = Vector3.Distance(other.Position, racer.Position);
            if (distance < RacerRange)
            {
                racers.Append(Invariant($"{(racers.Length > 0 ? " " : "")}{i}:{distance:F1}:{other.StatusFlags:X}:{other.Stamina:F2}:{Gap(other.Position)}:{Lane(other.Position)}"));
            }
        }

        // Every other object close by that the columns above leave out: kind:id:distance.
        var objects = string.Join(' ', Svc.Objects
            .Where(o => o.BaseId != ChocoboRaceTrack.RacingChocoboDataId && o.Address != (Player.Object?.Address ?? 0) &&
                        !(o.ObjectKind == ObjectKind.EventObj && Player.DistanceTo(o) < 4f) && !(ChocoboRaceTrack.IsHazard(o) && Player.DistanceTo(o) < 8f) &&
                        Player.DistanceTo(o) < ObjectRange)
            .Select(o => Invariant($"{o.ObjectKind}:{o.BaseId}:{Player.DistanceTo(o):F1}")));
        var width = hasLanes && lanes.Count > 1 ? Invariant($"{ChocoboRaceTrack.GetLaneWidth(lanes, racer.Position) * (lanes.Count - 1):F1}") : "";
        var blocker = "";
        if (ChocoboRaceDriver.Blocker is { } block)
        {
            // The racer is found by its position, as the driver knows it by its object.
            var index = -1;
            var nearest = 2f;
            for (var i = 0; i < director->RacerCount; i++)
            {
                var d = Vector3.Distance(director->Racers[i].Position, block.Position);
                if (i != director->LocalRacerIndex && d < nearest)
                {
                    nearest = d;
                    index = i;
                }
            }

            blocker = Invariant($"{index}:{block.Gap:F1}:{(block.Closing is { } closing ? Invariant($"{closing:F2}") : "")}{(block.Passing ? ":P" : "")}");
        }

        var used = string.Join(' ', ChocoboRaceDriver.Used);
        ChocoboRaceDriver.Used.Clear();
        var passed = string.Join(' ', ChocoboRaceDriver.Passed);
        ChocoboRaceDriver.Passed.Clear();
        var jumps = string.Join(' ', ChocoboRaceDriver.Jumps);
        ChocoboRaceDriver.Jumps.Clear();
        var steer = ChocoboRaceDriver.State;
        var target = steer?.Target is { } aim ? Invariant($"{aim:F2}") : "";
        var stopsAt = steer is { } state ? Invariant($"{state.Rest:F2}") : "";
        Lines.AppendLine(Invariant($"{director->StateTimer:F3},{director->Progress:F4},{racer.Stamina:F3},{ChocoboRaceReader.GetPlace(racer)},{ChocoboRaceDriver.CurrentLane},{ChocoboRaceReader.GetHudState()},{racer.StatusFlags:X},{B(director->IsAccelerating)},{B(director->IsTurningLeft)},{B(director->IsTurningRight)},{(int)racer.Turn},{B(director->IsDecelerating)},{director->HeldItem},{racer.Position.X:F2},{racer.Position.Y:F2},{racer.Position.Z:F2},{target},{stopsAt},{steer?.Reason},{near},{racers},{objects},{ChocoboRaceCorners.Speed:F2},{width},{blocker},{used},{(steer is { } now ? Invariant($"{now.Lateral:F2}") : "")},{(steer?.Sliding == true ? 1 : 0)},{ChocoboRaceDriver.Pickup},{passed},{jumps},{ChocoboRaceDriver.Dodge}"));
    }

    // At the results: adds every racer's place and time to the log saved at the finish line.
    public static void Finish()
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director))
        {
            return;
        }

        var path = savedPath ?? (Lines.Length > 0 ? Save() : null);
        savedPath = null;
        if (path == null)
        {
            return;
        }

        var results = new StringBuilder();
        for (var i = 0; i < director->RacerCount; i++)
        {
            ref var racer = ref director->Racers[i];
            results.AppendLine(Invariant($"# racer {i}{(i == director->LocalRacerIndex ? " (you)" : "")} place={ChocoboRaceReader.GetPlace(racer)} time={racer.FinishTime} stamina={racer.Stamina:F3}"));
        }

        try
        {
            File.AppendAllText(path, results.ToString());
            _ = new TickScheduler(() => AppendChocobo(path), AfterRaceMs);
        }
        catch (Exception e)
        {
            Svc.Log.Error(e, "[ChocoboRacing] Could not write the race log");
        }
    }

    private static string? Save()
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "RaceLogs"));
            var path = Path.Combine(folder.FullName, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.csv");
            File.WriteAllText(path, Lines.ToString());
            return path;
        }
        catch (Exception e)
        {
            Svc.Log.Error(e, "[ChocoboRacing] Could not write the race log");
            return null;
        }
        finally
        {
            Lines.Clear();
        }
    }

    private static void AppendChocobo(string path)
    {
        try
        {
            File.AppendAllText(path, $"# after {DescribeChocobo()}{Environment.NewLine}");
        }
        catch (Exception e)
        {
            Svc.Log.Error(e, "[ChocoboRacing] Could not write the race log");
        }
    }

    private static string DescribeChocobo()
    {
        var manager = RaceChocoboManager.Instance();
        if (manager == null || manager->State != RaceChocoboManager.RaceChocoboState.Loaded)
        {
            return "chocobo data not loaded";
        }

        return Invariant($"rank={manager->Rank} exp={manager->ExperienceCurrent}/{manager->ExperienceMax} rating={manager->GetRating()} pedigree={manager->GetPedigreeLevel()} sessions={manager->SessionsAvailable} speed={manager->MaximumSpeed}% acceleration={manager->Acceleration}% endurance={manager->Endurance}% stamina={manager->Stamina}% cunning={manager->Cunning}% abilities={manager->AbilityHereditary},{manager->AbilityLearned}");
    }

    private static int B(bool value) => value ? 1 : 0;

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
