using System;
using System.Collections.Generic;

namespace Saucy.ChocoboRacing;

public enum ChocoboRaceRoulette : byte
{
    SagoliiRoad = 18,
    CostaDelSol = 19,
    TranquilPaths = 20,
    Random = 21,
    SagoliiRoadNpc = 22,
    CostaDelSolNpc = 23,
    TranquilPathsNpc = 24,
    RandomNpc = 25,
}

[Serializable]
public class ChocoboRacingSettings
{
    public ChocoboRaceRoulette Roulette { get; set; } = ChocoboRaceRoulette.Random;
    public int RaceCount { get; set; } = 1;
    public bool WinsOnly { get; set; }
    public int RankGoal { get; set; }
    public bool RetireAutomatically { get; set; }

    public int PermissionsPerPedigree { get; set; } = 10;
    public bool GatesWhileWaiting { get; set; } = true;
    public bool DiscardLeftoverPermissions { get; set; }
    public uint NameFirstWord { get; set; }
    public uint NameSecondWord { get; set; }
    public bool TrainRecommendedStats { get; set; }
    public List<int> TrainedStats { get; set; } = [];
    public bool StartedByBreedingRun { get; set; }
    public bool StartedByGateRunner { get; set; }
    public int PingCorrection { get; set; }
    public int CooldownSeconds { get; set; } = 1;
    public bool FreeLane { get; set; } = true;
    public int PreferredLaneMin { get; set; } = 3;
    public int PreferredLaneMax { get; set; } = 4;
    public int FinalSprintPercent { get; set; } = 47;
    public List<uint> ExcludedItems { get; set; } = [];
    public bool UseAbilities { get; set; } = true;
    public List<uint> ExcludedAbilities { get; set; } = [];
    public bool ShowSteeringOverlay { get; set; }

    // Accelerate the whole race instead of pacing stamina: in race logs, coasting saved less time than it cost.
    public bool AlwaysAccelerate { get; set; } = true;
    // With no preferred lane: plan the inside line of each corner ahead of time and hold it through the corner.
    public bool PlannedCorners { get; set; } = true;
    // Use stamina items at once, and use whatever is held before reaching a treasure coffer, so no coffer is lost.
    public bool ClearItemSlot { get; set; } = true;
    // Keep Choco Esuna for Lamed and Heavy (and Distracted with an item to use) instead of the first enfeeblement.
    public bool SaveEsuna { get; set; } = true;
    // On narrow stretches (under 6 yalms wide), do not pass racers and keep a lane away from the walls.
    public bool CarefulWhenNarrow { get; set; } = true;
    // Move across the track, away from a racer who has just used a Briar Caltrop, until its ring is gone.
    public bool DodgeCaltrops { get; set; } = true;
}
