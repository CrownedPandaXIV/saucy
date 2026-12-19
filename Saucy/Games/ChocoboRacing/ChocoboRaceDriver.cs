using Dalamud.Hooking;
using ECommons;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Saucy.ChocoboRacing;

// Steering, acceleration and item use from Chocoholic by kawaii.
// While driving, the HandleInput hook sends the race commands itself instead of reading the player's binds.
internal static unsafe class ChocoboRaceDriver
{
    private enum Command
    {
        Forward,
        Left,
        Right,
        Back
    }

    private const int AccelerateOn = 10;
    private const int AccelerateOff = 11;
    private const int TurnLeftOn = 12;
    private const int TurnLeftOff = 13;
    private const int TurnRightOn = 14;
    private const int TurnRightOff = 15;
    private const int JumpCommand = 16;
    private const int BrakeOn = 22;
    private const int BrakeOff = 23;
    private const float StickThreshold = 0.4f; // the game's own threshold for the movement sticks

    private const float SprintBudget = 100f;
    private const float ConserveBudget = 88f;
    private const float BlockRange = 9f; // yalms: a side lane to pass in is one with no racer this far ahead
    private const float PassRange = 5f; // yalms: a racer ahead in this lane is only passed once this close...
    private const float MinClosingSpeed = 1f; // ...and only while this chocobo is gaining on it, in yalms a second
    private const long PassRetryMs = 8000; // a racer the go-around ran out of time on is not gone around again for this long
    private const float WatchRange = 12f; // yalms: a racer ahead is watched from here on, so its speed is known in time
    private const long ClosingWindowMs = 500; // the gap's change is measured over about this long
    private const int CaltropThrownRow = 11; // ChocoboRaceStatus rows (status bits 0x800 and 0x1000) seen in race logs on a racer
    private const int CaltropRingRow = 12;   // who used a Briar Caltrop: 3 seconds of wind-up, then 3 seconds of the draining ring
    private const float CaltropWatchRange = 8f;  // yalms between the chocobos: a caltrop this close is dodged (the ring reaches about 5)
    private const float CaltropTrackRange = 15f; // yalms: racers this close have their gap along the track followed
    private const float MinOpeningSpeed = 0.3f;  // yalms a second: a racer ahead pulling away this fast is not dodged
    private const float CaltropClearance = 7f;   // yalms across the track to keep from that racer; the ring reached at least 5
    private const float CaltropReach = 4f;       // yalms: this chocobo's own Briar Caltrop is only used with a racer this close
                                                 // (the ring caught one 3.3 away; one 4.8 away when it was used drifted out)...
    private const float KeepingPace = 1f;        // ...whose gap along the track changes slower than this, in yalms a second
    private const float PassedBy = 1.5f; // yalms past the racer at which the pass is over
    private const float CrowdRange = 10f;
    private const long GoAroundCommitMs = 2500;
    private const long DriveStaleMs = 500;
    private const float SteerStart = 0.35f;
    private const float EdgeLane = 0.05f; // lanes: a target this near the first or last lane is at the track's edge
    private const float PickupTolerance = 0.5f; // yalms: going for a panel or coffer, steering corrects until this close
    private const float SteerStop = 0.12f;
    private const float LaneSnap = 0.3f; // lanes from the target at which the game likely clamps the chocobo onto it
    private const float TurnAcceleration = 3.4f; // yalms/s², fitted from race logs (2.6 lanes/s² at the median 1.3 yalm lane)
    private const float MinLaneWidth = 0.5f; // yalms; where the outer lanes meet, the spacing says nothing about the turn
    private const float MaxLaneWidth = 2.5f;
    private const float DefaultCoastSeconds = 0.8f;
    private const float DefaultReleaseDelay = 0.26f;
    private const float DefaultShortestTurn = 0.45f;
    private const long SlideTimeoutMs = 1500;
    private const float SlideRestart = 0.75f;
    // Steering back soon after a turn needs this many lanes off target. Even a tap is stretched by the server and moves
    // the chocobo 0.1-0.9 lanes, so smaller corrections overshoot the other way and the chocobo sways.
    private const float CounterSteerStart = 1.0f;
    private const long CounterSteerWindowMs = 2000;
    private const float CornerLookAhead = 40f; // yalms of track to find the inside lane over, with no preferred lane
    private const float CornerMinSaving = 1.5f; // yalms the inside lane must save over that stretch to count as a corner
    private const float CornerSwitchMargin = 0.5f; // yalms another lane must be shorter by to become the inside lane
    private const long InsideLaneCheckMs = 250;
    private const float TargetRange = 60f; // yalms ahead to go for or dodge objects; they were taken from ~120-150 before
    private const float TapDistance = 0.5f; // yalms the shortest turn moves the chocobo sideways, median from race logs
    private const long BlockedAfterMs = 700;
    private const float BlockedSpeed = 0.3f;
    private const int BadPanelClearance = 4;
    private const float TrackPerLaneChange = 3f;
    private const float PickupReachedGap = 5f; // yalms: a turn starts about 0.3 s after the key, and the chocobo covers ~4 by then
    private const uint Heavy = 630;
    private const uint Tireless = 631;
    private const uint Frenzied = 632;
    private const uint SuperSprint = 1058;
    private const uint Lamed = 633;
    private const uint Distracted = 635;
    private const uint ChocoAether = 4;
    private const float CofferClearRange = 25f; // yalms before a treasure coffer to use the held item
    private const float CofferOpenedRange = 6f; // yalms: a coffer this close is the one being opened (the item comes about 4 out)
    private const float NarrowTrackWidth = 6f; // yalms between the outer lanes below which the track counts as narrow
    private const int SprintBoost = 2;
    private static readonly uint[] Enfeebled = [Heavy, Frenzied, 633, 634, 635]; // Lamed, Silenced, Distracted

    private delegate void HandleInputDelegate(RaceChocoboDirector* director);

    private static Hook<HandleInputDelegate>? handleInputHook;
    private static readonly HashSet<Command> Wanted = [];
    private static bool jumpWanted;
    private static long lastDriveAt;
    private static bool sprinting;
    private static int goAroundLane = -1;
    private static long goAroundUntil;
    private static ulong? passing; // the racer being passed
    private static (ulong Racer, long Until)? passGivenUp; // the last racer a go-around ran out of time on
    private static ulong? watched; // the nearest racer ahead in this lane, with its gap over the last moment
    private static readonly List<(float Gap, long At)> WatchedGaps = [];
    private static readonly (float Gap, long At, float? Opening)[] RacerGaps = new (float, long, float?)[16]; // by racer index
    private static readonly float?[] RacerGapNow = new float?[16]; // the gap to each racer close by now; null when further off
    private static (int Racer, float Side)? caltropDodge; // the side of the racer with the caltrop that the dodge keeps to
    private static Command? steering;
    private static long steeringSince;
    private static float steeringFromSpeed;
    private static long settleUntil;
    private static float lastLateral = float.NaN;
    private static float lateralSpeed;
    private static float learnedLead = float.NaN; // kept between races, as are the samples below
    private static readonly List<float> ReleaseDelays = [];
    private static long releasedAt;
    private static int lastServerTurn;
    private static int insideLane = -1;
    private static long insideLaneCheckedAt;
    private static (int Sign, long At) lastTurnEnd; // the server's last turn, from when it ended
    private static long serverTurnSince;
    private static readonly List<float> ShortestTurns = [];
    private static (float Lateral, float Speed, long At)? drift;
    private static (ulong Id, bool Bad, int DodgeLane)? commitment;
    private static bool steeringForPickup; // this frame's target is a panel or coffer: steer to it in yalms, not lanes
    private static (ulong Id, uint BaseId, float Closest, float LateralThen, float Target, float Height)? pickup; // for the race log

    public static bool IsPausedForManualInput => !EzThrottler.Check("Saucy.ChocoboRacing.ManualInput");

    public static float ManualPauseSecondsLeft => EzThrottler.GetRemainingTime("Saucy.ChocoboRacing.ManualInput") / 1000f;

    public static int CurrentLane { get; private set; } = -1;

    private static ChocoboRacingSettings Cfg => C.ChocoboRacing;

    // For the debug overlay.
    internal readonly record struct SteerState(
        float Lateral, float? Target, float Rest, int Steering, int ServerTurn, bool Sliding, string Reason, ulong? ObjectId, bool ObjectBad);

    public static SteerState? State { get; private set; }

    // For the race log: the racer ahead in this lane (or the one being passed), its gap and how fast it is closing.
    internal readonly record struct BlockerState(Vector3 Position, float Gap, float? Closing, bool Passing);

    public static BlockerState? Blocker { get; private set; }

    // For the race log: the items and abilities used since the log last took them, as item:id or ability:id.
    internal static readonly List<string> Used = [];

    // For the race log: each panel or coffer gone for, once passed, as baseId:closest:lateral:target:height, with the
    // closest distance across the ground in yalms, where across the track (in lanes) the chocobo and the pickup were
    // then, and how far above the chocobo the pickup was then, in yalms.
    internal static readonly List<string> Passed = [];

    // For the race log: the panel or coffer being gone for now, as baseId:distance:height:air, with the distance across
    // the ground and the height above the chocobo in yalms, and air 1 when Saucy counts it as floating (one to jump for).
    public static string Pickup { get; private set; } = "";

    // For the race log: jumps since the log last took them, as want:distance when Saucy decides to jump (distance to the
    // coffer in yalms, straight line) and sent when the jump goes to the game.
    internal static readonly List<string> Jumps = [];

    // For the race log: the purple or red panel or hazard being dodged now, as panel:dodge:gap:apart, with where across
    // the track the panel and the lane picked to dodge it are (in lanes), how far ahead the panel is along the track and
    // how far across the track the dodge lane is from it, both in yalms.
    public static string Dodge { get; private set; } = "";
    private static bool pickupInAir;
    private static bool abilityUsed; // an ability was used since the race began or the last Choco Aether, so one can be used again

    private static string steerReason = "";

    private static bool IsDriving => Environment.TickCount64 - lastDriveAt < DriveStaleMs;

    public static void EnableHook()
    {
        if (handleInputHook != null)
        {
            return;
        }

        try
        {
            handleInputHook = Svc.Hook.HookFromAddress<HandleInputDelegate>(RaceChocoboDirector.Addresses.HandleInput.Value, HandleInputDetour);
            handleInputHook.Enable();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[ChocoboRacing] Could not hook RaceChocoboDirector.HandleInput");
            DisableHook();
        }
    }

    public static void DisableHook()
    {
        Release();
        handleInputHook?.Dispose();
        handleInputHook = null;
    }

    public static void Drive()
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director) ||
            director->State != RaceChocoboDirector.RaceState.Racing ||
            !ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out var lanes) ||
            !GenericHelpers.IsScreenReady())
        {
            Release();
            return;
        }

        ChocoboRaceCourse.Update(Svc.ClientState.TerritoryType, director, lanes, Player.Position);
        ChocoboRaceCorners.TrackSpeed(Player.Position);
        var hasRacer = ChocoboRaceReader.TryGetLocalRacer(out var racer);
        if (hasRacer && racer.HasFinished)
        {
            Release();
            return;
        }

        var commands = new HashSet<Command>();
        if (hasRacer && ShouldSprint(racer))
        {
            commands.Add(Command.Forward);
        }

        if (IsPausedForManualInput)
        {
            StopSteering();
        }
        else if (!ChocoboRaceTrack.IsInNoSteerArea(Svc.ClientState.TerritoryType, Player.Position))
        {
            var currentLane = ChocoboRaceTrack.GetClosestLaneIndex(lanes, Player.Position, out _);
            CurrentLane = currentLane;
            UseHotbar();
            if (ChocoboRaceTrack.TryGetLateral(lanes, Player.Position, out var lateral))
            {
                var laneWidth = Math.Clamp(ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position), MinLaneWidth, MaxLaneWidth);
                Steer(lateral, GetSteerTarget(lanes, currentLane, lateral), hasRacer ? ServerTurn(racer) : 0, laneWidth, lanes.Count - 1, commands);
            }
            else
            {
                StopSteering();
            }
        }
        else
        {
            StopSteering();
        }

        Wanted.Clear();
        Wanted.UnionWith(commands);
        lastDriveAt = Environment.TickCount64;
    }

    public static void Release()
    {
        Wanted.Clear();
        jumpWanted = false;
        lastDriveAt = 0;
        CurrentLane = -1;
        sprinting = false;
        goAroundLane = -1;
        goAroundUntil = 0;
        passing = null;
        passGivenUp = null;
        watched = null;
        WatchedGaps.Clear();
        Blocker = null;
        Array.Clear(RacerGaps);
        Array.Clear(RacerGapNow);
        caltropDodge = null;
        settleUntil = 0;
        commitment = null;
        steeringForPickup = false;
        pickupInAir = false;
        abilityUsed = false;
        Dodge = "";
        pickup = null;
        Pickup = "";
        insideLane = -1;
        insideLaneCheckedAt = 0;
        ChocoboRaceCorners.Reset();
        StopSteering();
    }

    private static void StopSteering()
    {
        steering = null;
        lastLateral = float.NaN;
        lateralSpeed = 0f;
        drift = null;
        releasedAt = 0;
        lastServerTurn = 0;
        lastTurnEnd = default;
        serverTurnSince = 0;
        State = null;
    }

    private static void HandleInputDetour(RaceChocoboDirector* director)
    {
        try
        {
            if (!IsDriving || !IsRacingChocobo())
            {
                handleInputHook!.Original(director);
                return;
            }

            if (HasManualInput())
            {
                EzThrottler.Throttle("Saucy.ChocoboRacing.ManualInput", 2000, true);
            }

            if (IsPausedForManualInput)
            {
                jumpWanted = false;
                handleInputHook!.Original(director);
                return;
            }

            Apply(director, ref director->IsAccelerating, Wanted.Contains(Command.Forward), AccelerateOn, AccelerateOff);
            Apply(director, ref director->IsTurningLeft, Wanted.Contains(Command.Left), TurnLeftOn, TurnLeftOff);
            Apply(director, ref director->IsTurningRight, Wanted.Contains(Command.Right), TurnRightOn, TurnRightOff);
            Apply(director, ref director->IsDecelerating, Wanted.Contains(Command.Back), BrakeOn, BrakeOff);
            if (jumpWanted)
            {
                jumpWanted = false;
                director->SendEventCommand(JumpCommand);
                AddJump("sent");
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "[ChocoboRacing] HandleInput detour failed");
            handleInputHook!.Original(director);
        }
    }

    private static void Apply(RaceChocoboDirector* director, ref bool active, bool wanted, int on, int off)
    {
        if (wanted == active)
        {
            return;
        }

        director->SendEventCommand(wanted ? on : off);
        active = wanted;
    }

    private static bool IsRacingChocobo()
    {
        var player = Control.GetLocalPlayer();
        return player != null && player->Mode == CharacterModes.RaceChocobo;
    }

    // The same inputs HandleInput reads.
    private static bool HasManualInput()
    {
        var input = UIInputData.Instance();
        if (input == null)
        {
            return false;
        }

        var stickX = input->GetAxisInput(3) / 100f;
        var stickY = input->GetAxisInput(4) / 100f;
        return MathF.Abs(stickX) >= StickThreshold || MathF.Abs(stickY) >= StickThreshold ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.MOVE_FORE) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.PAD_MAP_ZOOM) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.MOVE_LEFT) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.MOVE_STRIFE_L) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.MOVE_RIGHT) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.MOVE_STRIFE_R) ||
               input->IsInputIdDownIgnoreGamepadModifier(InputId.MOVE_BACK) ||
               input->IsInputIdPressedIgnoreGamepadModifier(InputId.JUMP) ||
               input->IsInputIdPressedIgnoreGamepadModifier(InputId.PAD_JUMPANDCANCELCAST);
    }

    // Pacing from wahcobo by wah.
    private static bool ShouldSprint(RaceChocoboDirector.Racer racer)
    {
        if (Cfg.AlwaysAccelerate)
        {
            return true;
        }

        var progress = ChocoboRaceReader.GetProgressPercent();
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        if (ChocoboRaceReader.HasStatus(racer, Tireless) || ChocoboRaceReader.HasStatus(racer, SuperSprint) ||
            racer.HasStatus(SprintBoost) || progress >= Cfg.FinalSprintPercent)
        {
            return true;
        }

        if (stamina <= 3)
        {
            return false;
        }

        var budget = stamina + progress;
        var run = progress / 100f;
        var ease = ConserveBudget + (99f - ConserveBudget) * run * run;
        sprinting = budget >= (sprinting ? ease : MathF.Max(ease, SprintBudget));
        return sprinting;
    }

    // Turns build sideways speed while the server applies them, and the chocobo slides on afterwards. The server ends a
    // turn late and stretches taps, so turns are let go when the predicted resting point reaches the target.
    private static void Steer(float lateral, float? target, int serverTurn, float laneWidth, int lastLane, HashSet<Command> commands)
    {
        var dt = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance()->FrameDeltaTime;
        if (!float.IsNaN(lastLateral) && dt > 0f)
        {
            lateralSpeed = lateralSpeed * 0.7f + (lateral - lastLateral) / dt * 0.3f;
        }

        lastLateral = lateral;
        var now = Environment.TickCount64;
        if (serverTurn != 0 && lastServerTurn == 0)
        {
            serverTurnSince = now;
        }

        if (serverTurn == 0 && lastServerTurn != 0)
        {
            lastTurnEnd = (lastServerTurn, now);
        }

        if (serverTurn == 0 && lastServerTurn != 0 && steering == null)
        {
            var delay = (now - releasedAt) / 1000f;
            var heldAfterStart = (releasedAt - serverTurnSince) / 1000f;
            if (releasedAt > 0 && serverTurnSince > 0 && heldAfterStart < 0.15f)
            {
                AddSample(ShortestTurns, (now - serverTurnSince) / 1000f);
            }
            else if (releasedAt > 0 && heldAfterStart >= 0.6f && delay < 1.5f)
            {
                AddSample(ReleaseDelays, delay);
            }

            drift = (lateral, lateralSpeed, now);
        }

        lastServerTurn = serverTurn;
        if (drift is { } d && serverTurn == 0 && (MathF.Abs(lateralSpeed) < 0.15f * MathF.Abs(d.Speed) || now - d.At > SlideTimeoutMs))
        {
            if (MathF.Abs(d.Speed) > 0.5f)
            {
                var observed = Math.Clamp((lateral - d.Lateral) / d.Speed, 0.05f, 1.5f);
                learnedLead = float.IsNaN(learnedLead) ? observed : learnedLead * 0.7f + observed * 0.3f;
                Svc.Log.Debug($"[ChocoboRacing] Slid {lateral - d.Lateral:F2} lanes after the server ended a turn at {d.Speed:F2} lanes/s; coasting time now {learnedLead:F2}s, release delay {GetReleaseDelay():F2}s, shortest turn {Median(ShortestTurns, DefaultShortestTurn):F2}s");
            }

            drift = null;
        }

        var coast = float.IsNaN(learnedLead) ? DefaultCoastSeconds : learnedLead;
        var releaseDelay = GetReleaseDelay();
        var shortestTurn = Median(ShortestTurns, DefaultShortestTurn);

        float TurnLeft(bool serverStarted) =>
            MathF.Max(releaseDelay, shortestTurn - (serverStarted ? (now - serverTurnSince) / 1000f : 0f));

        float Rest(float seconds, int direction)
        {
            var push = direction * TurnAcceleration / laneWidth; // narrow lanes are crossed faster
            return lateral + lateralSpeed * seconds + 0.5f * push * seconds * seconds + (lateralSpeed + push * seconds) * coast;
        }

        var steeringSign = steering == Command.Right ? 1 : steering == Command.Left ? -1 : 0;
        State = new SteerState(lateral, target, steeringSign != 0 ? Rest(TurnLeft(serverTurn == steeringSign), steeringSign) : Rest(0f, 0), steeringSign,
            serverTurn, drift != null, steerReason, commitment?.Id, commitment?.Bad == true);

        if (steering is { } held)
        {
            var sign = held == Command.Right ? 1 : -1;
            if (now - steeringSince > BlockedAfterMs && (lateralSpeed - steeringFromSpeed) * sign < BlockedSpeed)
            {
                // Blocked by a rail or another chocobo.
                steering = null;
                releasedAt = now;
                settleUntil = now + 400;
                return;
            }

            if (serverTurn != sign && now - steeringSince < 300)
            {
                commands.Add(held);
                return;
            }

            if (target is { } aim && MathF.Abs(aim - lateral) > LaneSnap && (aim - Rest(TurnLeft(serverTurn == sign), sign)) * sign > SteerStop)
            {
                commands.Add(held);
                return;
            }

            steering = null;
            releasedAt = now;
            return;
        }

        if (now < settleUntil || serverTurn != 0 || target is not { } goal)
        {
            return;
        }

        // The track's edge stops the chocobo, so going for an edge lane it cannot overshoot. Steering back from a
        // predicted overshoot past the edge left it most of a lane short of a coffer there.
        var rest = Rest(0f, 0);
        if (goal <= EdgeLane)
        {
            rest = MathF.Max(rest, 0f);
        }
        else if (goal >= lastLane - EdgeLane)
        {
            rest = MathF.Min(rest, lastLane);
        }

        var off = goal - rest;
        var direction = off > 0f ? 1 : -1;
        var counterSteer = direction == -lastTurnEnd.Sign && now - lastTurnEnd.At < CounterSteerWindowMs;
        // Going for a panel or coffer, the chocobo has to pass within about a yalm of it. The thresholds below are in
        // lanes, and on a wide stretch (lanes 2.3 yalms apart) they left it 1 to 1.7 yalms off, so there they are capped.
        var tolerance = steeringForPickup ? PickupTolerance / MathF.Max(laneWidth, 0.1f) : float.MaxValue;
        // A turn is only worth starting if even a tap leaves the chocobo nearer the goal than not turning. The turn model
        // makes a tap about three times too big, which blocked every single lane change, so a measured tap is used here.
        if (MathF.Abs(goal - lateral) <= MathF.Min(LaneSnap, tolerance) ||
            MathF.Abs(off) <= MathF.Min(counterSteer ? CounterSteerStart : drift != null ? SlideRestart : SteerStart, tolerance) ||
            MathF.Abs(off - direction * TapDistance / laneWidth) >= MathF.Abs(off))
        {
            return;
        }

        drift = null;
        steering = direction > 0 ? Command.Right : Command.Left;
        steeringSince = now;
        steeringFromSpeed = lateralSpeed;
        commands.Add(steering.Value);
    }

    private static float GetReleaseDelay() => Median(ReleaseDelays, DefaultReleaseDelay);

    private static float Median(List<float> samples, float fallback)
    {
        if (samples.Count < 3)
        {
            return fallback;
        }

        var sorted = samples.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    private static void AddSample(List<float> samples, float value)
    {
        samples.Add(value);
        if (samples.Count > 30)
        {
            samples.RemoveAt(0);
        }
    }

    private static int ServerTurn(RaceChocoboDirector.Racer racer) => (int)racer.Turn switch
    {
        1 => -1,
        2 => 1,
        _ => 0
    };

    // On a narrow stretch (the Costa del Sol pier, for one) a single tap crosses a whole lane, so passing and aiming for
    // the edge lanes put the chocobo into the wall. There it does not pass, and keeps a lane away from either wall.
    private static float? GetSteerTarget(List<List<Vector3>> lanes, int currentLane, float lateral)
    {
        var narrow = Cfg.CarefulWhenNarrow && lanes.Count > 2 &&
                     ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position) * (lanes.Count - 1) < NarrowTrackWidth;
        if (narrow)
        {
            goAroundLane = -1;
            passing = null;
        }

        var target = ChooseSteerTarget(lanes, currentLane, lateral, narrow);
        // A panel or coffer is always on the track, so it is gone for even in an edge lane: one at the edge where a
        // narrow stretch widens was missed while the chocobo was held a lane in until 1.4 seconds before it.
        return narrow && !steeringForPickup && target is { } aim ? Math.Clamp(aim, 1f, lanes.Count - 2f) : target;
    }

    private static float? ChooseSteerTarget(List<List<Vector3>> lanes, int currentLane, float lateral, bool narrow)
    {
        var now = Environment.TickCount64;
        var closing = WatchRacerAhead(lanes, currentLane, now);
        // Before anything that returns early, such as dodging a purple or red panel: the caltrop rule reads these gaps,
        // and while they were not followed it went by old ones.
        TrackRacerGaps(lanes, currentLane, now);
        steeringForPickup = false;
        var target = ChooseTarget(lanes, lateral, out var committed);
        TrackPickup(lanes, lateral);
        if (committed && commitment?.Bad == true)
        {
            steerReason = "Dodging a purple or red panel or a hazard";
            return target;
        }

        // A caltrop ring drains more stamina in 3 seconds than a panel or coffer is worth, so it comes before pickups
        // and passing. The ring follows the racer who used it, so the way out is across the track, away from them.
        if (Cfg.DodgeCaltrops && GetCaltropEscape(lanes, currentLane, lateral, narrow) is { } escape)
        {
            goAroundLane = -1;
            passing = null;
            steerReason = $"Moving away from a caltrop (racer {escape.Racer})";
            return escape.Lateral;
        }

        if (committed)
        {
            steeringForPickup = true;
            steerReason = "Going for a panel or box";
            return target;
        }

        // The go-around lane stays the target until the time is up or the racer is passed, even once the chocobo is
        // nearest to it. Dropping it halfway across sent the chocobo back, as the racer being passed also counts as ahead
        // in the lane next to it; once this chocobo is past it, it counts as ahead nowhere.
        if (goAroundLane >= 0 && goAroundLane < lanes.Count && now < goAroundUntil)
        {
            var passed = passing is { } id ? ChocoboRaceTrack.GetRacerGap(lanes[goAroundLane], Player.Position, id) : null;
            if (passed is { } gap)
            {
                Blocker = new BlockerState(gap.Position, gap.Gap, null, true);
            }

            if (passed is { Gap: > -PassedBy })
            {
                steerReason = $"Going around a racer (lane {goAroundLane + 1})";
                return ChocoboRaceTrack.GetLaneLateral(lanes, goAroundLane, Player.Position);
            }
        }
        else if (goAroundLane >= 0 && goAroundLane < lanes.Count && passing is { } slow &&
                 ChocoboRaceTrack.GetRacerGap(lanes[goAroundLane], Player.Position, slow) is { Gap: > -PassedBy })
        {
            // The time ran out with the racer still beside or ahead: gaining that slowly, going around it again at once
            // only kept the chocobo in an outside lane through the corners.
            passGivenUp = (slow, now + PassRetryMs);
        }

        goAroundLane = -1;
        passing = null;
        // Only a racer close ahead that this chocobo is gaining on is passed: one as fast or faster is no hold-up.
        if (!narrow && watched is { } blocker && Blocker is { Passing: false, Gap: <= PassRange } && closing >= MinClosingSpeed &&
            !(passGivenUp is { } givenUp && givenUp.Racer == blocker && now < givenUp.Until))
        {
            goAroundLane = Beside(lanes, currentLane);
            goAroundUntil = now + GoAroundCommitMs;
            passing = blocker;
            steerReason = $"Going around a racer (lane {goAroundLane + 1})";
            return ChocoboRaceTrack.GetLaneLateral(lanes, goAroundLane, Player.Position);
        }

        steerReason = Cfg.FreeLane && Cfg.PlannedCorners ? ChocoboRaceCorners.Reason
            : target == null ? "Holding course" : Cfg.FreeLane ? $"Taking the inside of the corner (lane {insideLane + 1})" : "Back to the preferred lanes";
        return target;
    }

    private static void AddJump(string entry)
    {
        Jumps.Add(entry);
        if (Jumps.Count > 20)
        {
            Jumps.RemoveAt(0); // the log is off, so nothing takes them
        }
    }

    // Follows the panel or coffer being gone for, for the race log: how close the chocobo gets to it, and where.
    private static void TrackPickup(List<List<Vector3>> lanes, float lateral)
    {
        var current = commitment is { Bad: false } kept ? kept.Id : (ulong?)null;
        if (pickup is { } done && done.Id != current)
        {
            Passed.Add(FormattableString.Invariant($"{done.BaseId}:{done.Closest:F2}:{done.LateralThen:F2}:{done.Target:F2}:{done.Height:F1}"));
            if (Passed.Count > 20)
            {
                Passed.RemoveAt(0); // the log is off, so nothing takes them
            }

            pickup = null;
        }

        Pickup = "";
        if (current is not { } id || Svc.Objects.FirstOrDefault(o => o.GameObjectId == id) is not { } obj)
        {
            return;
        }

        var position = Player.Position;
        var distance = Vector2.Distance(new Vector2(position.X, position.Z), new Vector2(obj.Position.X, obj.Position.Z)); // coffers float
        var target = ChocoboRaceTrack.TryGetLateral(lanes, obj.Position, out var across) ? across : float.NaN;
        var height = obj.Position.Y - position.Y;
        if (pickup is not { } tracked || tracked.Id != id)
        {
            pickup = (id, obj.BaseId, distance, lateral, target, height);
        }
        else if (distance < tracked.Closest)
        {
            pickup = tracked with { Closest = distance, LateralThen = lateral, Target = target, Height = height };
        }

        Pickup = FormattableString.Invariant($"{obj.BaseId}:{distance:F1}:{height:F1}:{(pickupInAir ? 1 : 0)}");
    }

    // The nearest racer close by with a caltrop winding up or its ring out, and where across the track to go to keep
    // clear of them: on this chocobo's side of them, or on the roomier side when level with them. The side is kept
    // until that racer's caltrop is gone. Not on a narrow stretch, where the ring covers the whole width, and not for a
    // racer ahead who is pulling away, as the ring follows them.
    private static (int Racer, float Lateral)? GetCaltropEscape(List<List<Vector3>> lanes, int currentLane, float lateral, bool narrow)
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director))
        {
            return null;
        }

        var nearest = CaltropWatchRange;
        var caster = -1;
        var casterLateral = 0f;
        for (var i = 0; i < director->RacerCount && i < RacerGaps.Length; i++)
        {
            if (i == director->LocalRacerIndex)
            {
                continue;
            }

            var other = director->Racers[i];
            if (RacerGapNow[i] is not { } gap || !other.HasStatus(CaltropThrownRow) && !other.HasStatus(CaltropRingRow))
            {
                continue;
            }

            var distance = Vector3.Distance(other.Position, Player.Position);
            var pullingAway = gap > 0f && RacerGaps[i].Opening >= MinOpeningSpeed;
            if (distance < nearest && !pullingAway && ChocoboRaceTrack.TryGetLateral(lanes, other.Position, out var across))
            {
                nearest = distance;
                caster = i;
                casterLateral = across;
            }
        }

        var laneWidth = ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position);
        if (caster < 0 || narrow || laneWidth <= 0f)
        {
            caltropDodge = caster < 0 ? null : caltropDodge;
            return null;
        }

        var last = lanes.Count - 1f;
        if (caltropDodge is not { } dodge || dodge.Racer != caster)
        {
            var level = Math.Abs(lateral - casterLateral) * laneWidth < 1f;
            dodge = (caster, level ? casterLateral < last / 2f ? 1f : -1f : Math.Sign(lateral - casterLateral));
            caltropDodge = dodge;
        }

        var aim = Math.Clamp(casterLateral + dodge.Side * CaltropClearance / laneWidth, 0f, last);
        // Already further out than that: stay there rather than drift back towards them.
        return (caster, dodge.Side > 0f ? Math.Max(aim, lateral) : Math.Min(aim, lateral));
    }

    // Follows the gap along the track to each racer close by, and how fast it grows, measured over about half a second.
    private static void TrackRacerGaps(List<List<Vector3>> lanes, int currentLane, long now)
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director))
        {
            return;
        }

        var lane = lanes[Math.Clamp(currentLane, 0, lanes.Count - 1)];
        var mine = ChocoboRaceTrack.GetDistanceAlong(lane, Player.Position);
        for (var i = 0; i < director->RacerCount && i < RacerGaps.Length; i++)
        {
            var other = director->Racers[i];
            if (i == director->LocalRacerIndex || Vector3.Distance(other.Position, Player.Position) > CaltropTrackRange)
            {
                RacerGaps[i] = default;
                RacerGapNow[i] = null;
                continue;
            }

            var gap = ChocoboRaceTrack.GetDistanceAlong(lane, other.Position) - mine;
            RacerGapNow[i] = gap;
            ref var tracked = ref RacerGaps[i];
            if (tracked.At == 0)
            {
                tracked = (gap, now, null);
            }
            else if (now - tracked.At >= ClosingWindowMs)
            {
                tracked = (gap, now, (gap - tracked.Gap) * 1000f / (now - tracked.At));
            }
        }
    }

    // A racer close enough to be in this chocobo's own caltrop ring when it comes out, 3 seconds after it is used. The
    // ring follows this chocobo, so a racer falling behind or pulling away fast is out of it by then: racers within 6
    // yalms when it was used were 6 to 7 yalms off when the ring came out.
    private static bool IsRacerKeepingPace()
    {
        if (!ChocoboRaceReader.TryGetDirector(out var director))
        {
            return false;
        }

        for (var i = 0; i < director->RacerCount && i < RacerGaps.Length; i++)
        {
            if (RacerGapNow[i] != null && RacerGaps[i].Opening is { } opening && MathF.Abs(opening) < KeepingPace &&
                Vector3.Distance(director->Racers[i].Position, Player.Position) <= CaltropReach)
            {
                return true;
            }
        }

        return false;
    }

    // Keeps track of the nearest racer ahead in this lane and returns how fast this chocobo is closing on it, in yalms
    // a second, or null until that is known.
    private static float? WatchRacerAhead(List<List<Vector3>> lanes, int currentLane, long now)
    {
        var ahead = currentLane >= 0 ? ChocoboRaceTrack.GetRacerAhead(lanes[currentLane], Player.Position, WatchRange) : null;
        if (ahead is not { } racer)
        {
            watched = null;
            WatchedGaps.Clear();
            Blocker = null;
            return null;
        }

        if (watched != racer.Id)
        {
            watched = racer.Id;
            WatchedGaps.Clear();
        }

        WatchedGaps.Add((racer.Gap, now));
        WatchedGaps.RemoveAll(sample => now - sample.At > ClosingWindowMs * 2);
        float? closing = null;
        for (var i = WatchedGaps.Count - 1; i >= 0; i--)
        {
            if (now - WatchedGaps[i].At >= ClosingWindowMs)
            {
                closing = (WatchedGaps[i].Gap - racer.Gap) * 1000f / (now - WatchedGaps[i].At);
                break;
            }
        }

        Blocker = new BlockerState(racer.Position, racer.Gap, closing, false);
        return closing;
    }

    // The lane next to this one to pass in: one with no racer ahead if there is one, otherwise towards the middle.
    private static int Beside(List<List<Vector3>> lanes, int lane)
    {
        var last = lanes.Count - 1;
        int[] sides = lane > 0 && lane < last
            ? lane <= last / 2 ? [lane + 1, lane - 1] : [lane - 1, lane + 1]
            : [lane == 0 ? 1 : last - 1];
        // In a corner, pass on the inside rather than towards the middle, so passing does not take the corner wide.
        var corner = Cfg.FreeLane && Cfg.PlannedCorners ? ChocoboRaceCorners.GetCornerLane(lanes, Player.Position) : -1;
        if (corner >= 0 && sides.Length == 2 && Math.Abs(sides[1] - corner) < Math.Abs(sides[0] - corner))
        {
            sides = [sides[1], sides[0]];
        }
        foreach (var side in sides)
        {
            if (!ChocoboRaceTrack.IsRacerAhead(lanes[side], Player.Position, BlockRange))
            {
                return side;
            }
        }

        return sides[0];
    }

    // Only the next object ahead counts. A choice sticks until it is passed.
    private static float? ChooseTarget(List<List<Vector3>> lanes, float lateral, out bool committed)
    {
        committed = false;
        var last = lanes.Count - 1;
        var objects = Svc.Objects
            .Where(o => o.BaseId.EqualsAny(ChocoboRaceTrack.FlyingTreasures) ||
                        o.BaseId.EqualsAny(ChocoboRaceTrack.GroundTreasures) ||
                        o.BaseId.EqualsAny(ChocoboRaceTrack.BadTreasures) ||
                        ChocoboRaceTrack.IsHazard(o))
            .Select(o => (Id: o.GameObjectId, Bad: o.BaseId.EqualsAny(ChocoboRaceTrack.BadTreasures) || ChocoboRaceTrack.IsHazard(o),
                Moves: ChocoboRaceTrack.IsHazard(o), o.Position))
            .ToArray();
        var ahead = ChocoboRaceTrack.GetTargetsAhead(lanes, Player.Position, [.. objects.Select(o => o.Position)])
            .Where(t => t.Gap <= TargetRange)
            .Select(t => (t.Gap, t.Distance, t.InAir, objects[t.Index].Id, objects[t.Index].Bad, objects[t.Index].Moves,
                Lateral: ChocoboRaceTrack.TryGetLateral(lanes, objects[t.Index].Position, out var l) ? Math.Clamp(l, 0f, last) : t.Lane))
            .ToList();

        Dodge = "";
        if (ahead.Count == 0)
        {
            commitment = null;
        }
        else
        {
            var next = ahead[0];
            var laneWidth = ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position);
            if (commitment is { } kept && kept.Id == next.Id)
            {
                committed = true;
                if (kept.Bad)
                {
                    // A hazard can move into the lane picked to dodge it: pick again from where it is now.
                    if (next.Moves && MathF.Abs(kept.DodgeLane - next.Lateral) < BadPanelClearance)
                    {
                        var redodge = DodgeLane((int)MathF.Round(next.Lateral), lateral, last, next.Gap, NextPickupLateral(ahead, 1));
                        commitment = kept with { DodgeLane = redodge };
                        LogDodge(next.Lateral, redodge, next.Gap, laneWidth);
                        return ChocoboRaceTrack.GetLaneLateral(lanes, redodge, Player.Position);
                    }

                    LogDodge(next.Lateral, kept.DodgeLane, next.Gap, laneWidth);
                    return ChocoboRaceTrack.GetLaneLateral(lanes, kept.DodgeLane, Player.Position);
                }

                Jump(next.InAir, next.Distance);
                return next.Gap < PickupReachedGap ? AimPastPickup(ahead, lateral, last, lanes) : next.Lateral;
            }

            commitment = null;
            if (next.Bad && MathF.Abs(next.Lateral - lateral) < BadPanelClearance)
            {
                var dodge = DodgeLane((int)MathF.Round(next.Lateral), lateral, last, next.Gap, NextPickupLateral(ahead, 1));
                commitment = (next.Id, true, dodge);
                committed = true;
                LogDodge(next.Lateral, dodge, next.Gap, laneWidth);
                return ChocoboRaceTrack.GetLaneLateral(lanes, dodge, Player.Position);
            }

            if (!next.Bad && next.Gap >= MathF.Abs(next.Lateral - lateral) * TrackPerLaneChange)
            {
                commitment = (next.Id, false, -1);
                committed = true;
                Jump(next.InAir, next.Distance);
                return next.Gap < PickupReachedGap ? AimPastPickup(ahead, lateral, last, lanes) : next.Lateral;
            }
        }

        var min = Math.Clamp(Cfg.PreferredLaneMin - 1, 0, last);
        var max = Math.Clamp(Cfg.PreferredLaneMax - 1, min, last);
        var minLateral = ChocoboRaceTrack.GetLaneLateral(lanes, min, Player.Position);
        var maxLateral = ChocoboRaceTrack.GetLaneLateral(lanes, max, Player.Position);
        if (Cfg.FreeLane && Cfg.PlannedCorners)
        {
            var laneWidth = Math.Clamp(ChocoboRaceTrack.GetLaneWidth(lanes, Player.Position), MinLaneWidth, MaxLaneWidth);
            var planned = ChocoboRaceCorners.GetTargetLane(lanes, Player.Position, lateral, laneWidth);
            return planned >= 0 ? ChocoboRaceTrack.GetLaneLateral(lanes, planned, Player.Position) : null;
        }

        if (Cfg.FreeLane)
        {
            var inside = GetInsideLane(lanes);
            return inside >= 0 ? ChocoboRaceTrack.GetLaneLateral(lanes, inside, Player.Position) : null;
        }

        if (lateral >= minLateral - 0.5f && lateral <= maxLateral + 0.5f)
        {
            return null;
        }

        return lateral < minLateral ? minLateral : maxLateral;
    }

    // The inside lane of the corners coming up, or -1 on a straight. It changes only when another lane is clearly
    // shorter, so it does not flick between lanes that are about as long.
    private static int GetInsideLane(List<List<Vector3>> lanes)
    {
        var now = Environment.TickCount64;
        if (now - insideLaneCheckedAt < InsideLaneCheckMs)
        {
            return insideLane;
        }

        insideLaneCheckedAt = now;
        var lengths = ChocoboRaceTrack.GetLaneLengthsAhead(lanes, Player.Position, CornerLookAhead);
        if (lengths.Any(length => length is <= 0f or > CornerLookAhead * 2f))
        {
            return insideLane; // a lane projected onto another part of the course, such as across a bridge
        }

        var shortest = Array.IndexOf(lengths, lengths.Min());
        if (lengths.Max() - lengths[shortest] < CornerMinSaving)
        {
            insideLane = -1;
        }
        else if (insideLane < 0 || insideLane >= lengths.Length || lengths[insideLane] - lengths[shortest] > CornerSwitchMargin)
        {
            insideLane = shortest;
        }

        return insideLane;
    }

    private static void Jump(bool inAir, float distance)
    {
        pickupInAir = inAir;
        if (inAir && distance < 7f + Cfg.PingCorrection && EzThrottler.Throttle("Saucy.ChocoboRacing.Jump", 1000))
        {
            jumpWanted = true;
            AddJump(FormattableString.Invariant($"want:{distance:F1}"));
        }
    }

    // The panel or coffer being gone for is too close for a turn to change where the chocobo meets it: a correction
    // started 2 yalms from a blue panel only took effect past it, and its leftover turn the wrong way cost the gold
    // coffer 22 yalms after it. So the chocobo holds its course over it and lines up for whatever comes next: away from
    // a purple or red panel in its way, onto a panel or coffer it can reach, or, with neither, no new turn at all.
    private static float? AimPastPickup(List<(float Gap, float Distance, bool InAir, ulong Id, bool Bad, bool Moves, float Lateral)> ahead,
        float lateral, int last, List<List<Vector3>> lanes)
    {
        if (ahead.Count < 2)
        {
            return null;
        }

        var after = ahead[1];
        if (after.Bad)
        {
            return MathF.Abs(after.Lateral - lateral) < BadPanelClearance
                ? ChocoboRaceTrack.GetLaneLateral(lanes, DodgeLane((int)MathF.Round(after.Lateral), lateral, last, after.Gap, NextPickupLateral(ahead, 2)), Player.Position)
                : null;
        }

        return after.Gap >= MathF.Abs(after.Lateral - lateral) * TrackPerLaneChange ? after.Lateral : null;
    }

    // The first panel or coffer after the object at `from`, across the track in lanes, or null when none is in range.
    private static float? NextPickupLateral(List<(float Gap, float Distance, bool InAir, ulong Id, bool Bad, bool Moves, float Lateral)> ahead, int from)
    {
        for (var i = from; i < ahead.Count; i++)
        {
            if (!ahead[i].Bad)
            {
                return ahead[i].Lateral;
            }
        }

        return null;
    }

    private static void LogDodge(float panel, int dodge, float gap, float laneWidth) =>
        Dodge = FormattableString.Invariant($"{panel:F2}:{dodge}:{gap:F1}:{MathF.Abs(dodge - panel) * laneWidth:F1}");

    // A lane clear of the purple or red panel: the one nearest the chocobo, or with a panel or coffer after it, the one
    // nearest that pickup that the chocobo can still reach before the panel. Dodging a panel to one edge left a gold
    // coffer 29 yalms on at the other edge out of reach.
    private static int DodgeLane(int panelLane, float lateral, int last, float gap, float? toward)
    {
        var currentLane = (int)MathF.Round(lateral);
        var best = -1;
        for (var lane = 0; lane <= last; lane++)
        {
            if (Math.Abs(lane - panelLane) < BadPanelClearance)
            {
                continue;
            }

            if (best < 0 ||
                Math.Abs(lane - currentLane) < Math.Abs(best - currentLane) ||
                (Math.Abs(lane - currentLane) == Math.Abs(best - currentLane) && Math.Abs(lane * 2 - last) < Math.Abs(best * 2 - last)))
            {
                best = lane;
            }
        }

        if (best < 0)
        {
            return panelLane * 2 <= last ? last : 0;
        }

        if (toward is not { } pickup)
        {
            return best;
        }

        var reach = gap / TrackPerLaneChange;
        var nearPickup = best;
        for (var lane = 0; lane <= last; lane++)
        {
            if (Math.Abs(lane - panelLane) >= BadPanelClearance && MathF.Abs(lane - lateral) <= reach &&
                MathF.Abs(lane - pickup) < MathF.Abs(nearPickup - pickup))
            {
                nearPickup = lane;
            }
        }

        return nearPickup;
    }

    private static void UseHotbar()
    {
        var hotbars = RaptureHotbarModule.Instance();
        if (hotbars == null || Player.IsAnimationLocked || !ChocoboRaceReader.TryGetLocalRacer(out var racer))
        {
            return;
        }

        var holdingItem = ChocoboRaceReader.TryGetDirector(out var director) && director->HeldItem != 0;
        var coffer = Cfg.ClearItemSlot && holdingItem && IsCofferAhead(CofferClearRange);
        var slots = hotbars->PetHotbar.Slots;
        for (var i = 0; i < slots.Length; i++)
        {
            ref var slot = ref slots[i];
            if (slot.IsEmpty || slot.CommandId == 0)
            {
                continue;
            }

            var isItem = slot.CommandType == RaptureHotbarModule.HotbarSlotType.ChocoboRaceItem;
            var isAbility = slot.CommandType == RaptureHotbarModule.HotbarSlotType.ChocoboRaceAbility;
            if (isItem
                    ? Cfg.ExcludedItems.Contains(slot.CommandId) || !(coffer || ShouldUseItem(slot.CommandId, racer))
                    : !isAbility || !Cfg.UseAbilities || Cfg.ExcludedAbilities.Contains(slot.CommandId) || !ShouldUseAbility(slot.CommandId, racer, holdingItem, coffer))
            {
                continue;
            }

            if (ActionManager.Instance()->GetActionStatus(isItem ? ActionType.ChocoboRaceItem : ActionType.ChocoboRaceAbility, slot.CommandId) != 0 ||
                !EzThrottler.Throttle(isItem ? "Saucy.ChocoboRacing.UseItem" : "Saucy.ChocoboRacing.UseAbility", 1000))
            {
                continue;
            }

            fixed (RaptureHotbarModule.HotbarSlot* pointer = &slot)
            {
                hotbars->ExecuteSlot(pointer);
            }

            if (isAbility)
            {
                abilityUsed = true;
            }
            else if (slot.CommandId == ChocoAether)
            {
                abilityUsed = false;
            }

            Used.Add($"{(isItem ? coffer ? "item(coffer)" : "item" : "ability")}:{slot.CommandId}");
            if (Used.Count > 20)
            {
                Used.RemoveAt(0); // the log is off, so nothing takes them
            }
        }
    }

    // A treasure coffer within `range` yalms ahead. Only one race item can be held, so a coffer reached while holding
    // one gives nothing. The coffer the item just came from is still ahead for a moment, and counting it used every
    // item the moment it came, whatever the item rules said, so coffers this close are left out.
    private static bool IsCofferAhead(float range)
    {
        if (!ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out var lanes))
        {
            return false;
        }

        var coffers = Svc.Objects.Where(o => o.BaseId.EqualsAny(ChocoboRaceTrack.FlyingTreasures)).Select(o => o.Position).ToArray();
        return coffers.Length > 0 && ChocoboRaceTrack.GetTargetsAhead(lanes, Player.Position, coffers).Any(t => t.Gap > CofferOpenedRange && t.Gap <= range);
    }

    // Ability rules and stamina item rules from wahcobo by wah.
    private static bool ShouldUseAbility(uint abilityId, RaceChocoboDirector.Racer racer, bool holdingItem, bool cofferAhead)
    {
        if (!ChocoboRaceTrack.IsActiveAbility(abilityId))
        {
            return false;
        }

        var progress = ChocoboRaceReader.GetProgressPercent();
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        return abilityId switch
        {
            >= 1 and <= 3 => stamina < 40 || progress > 60,
            >= 4 and <= 6 => stamina < 60,
            >= 7 and <= 9 when Cfg.SaveEsuna => ChocoboRaceReader.HasStatus(racer, Lamed) || ChocoboRaceReader.HasStatus(racer, Heavy) ||
                                                (ChocoboRaceReader.HasStatus(racer, Distracted) && holdingItem && (cofferAhead || IsCofferAhead(CofferClearRange * 2f))),
            >= 7 and <= 9 => Enfeebled.Any(status => ChocoboRaceReader.HasStatus(racer, status)),
            >= 10 and <= 12 => ChocoboRaceReader.HasStatus(racer, Heavy) || stamina < 60,
            >= 13 and <= 15 => ChocoboRaceReader.HasStatus(racer, Frenzied) || stamina < 60,
            >= 16 and <= 18 or >= 22 and <= 27 or >= 48 and <= 50 or >= 55 and <= 57 => RivalsWithin(CrowdRange) >= 1,
            >= 19 and <= 21 or >= 52 and <= 54 => ChocoboRaceReader.GetPlace(racer) > 1,
            58 => progress > 80,
            _ => true
        };
    }

    private static int RivalsWithin(float range) =>
        Svc.Objects.Count(o => o.BaseId == ChocoboRaceTrack.RacingChocoboDataId && o.OwnerId != Player.Object?.EntityId && Player.DistanceTo(o) < range);

    private static bool ShouldUseItem(uint itemId, RaceChocoboDirector.Racer racer)
    {
        var stamina = ChocoboRaceReader.GetStaminaPercent(racer);
        return itemId switch
        {
            1 when Cfg.ClearItemSlot => stamina <= 90, // Choco Potion restores 10%
            2 when Cfg.ClearItemSlot => !ChocoboRaceReader.HasStatus(racer, Tireless) && !ChocoboRaceReader.HasStatus(racer, SuperSprint), // Stamina Tablet: no drain for 10 s
            1 => stamina < 85,
            2 => stamina < 60,
            ChocoAether => abilityUsed, // lets a used ability be used again, so it waits for one to have been used
            3 => !ChocoboRaceTrack.TryGetLanes(Svc.ClientState.TerritoryType, out var lanes) || CurrentLane < 0 ||
                 !ChocoboRaceTrack.IsRacerAhead(lanes[CurrentLane], Player.Position, 6f),
            5 or 6 or 9 => ChocoboRaceReader.GetPlace(racer) > 1, // Bacchus's Water, Graviball, Choco Meteor
            7 => IsRacerKeepingPace(), // Briar Caltrop; with a coffer ahead it is used anyway to free the slot
            10 => ChocoboRaceReader.TryGetRacerAhead(out var ahead) && ahead.Stamina > racer.Stamina, // Stamina Swapper
            11 => ChocoboRaceReader.TryGetDirector(out var director) && ChocoboRaceReader.GetPlace(racer) < director->RacerCount, // Spiderweb
            _ => true
        };
    }
}
