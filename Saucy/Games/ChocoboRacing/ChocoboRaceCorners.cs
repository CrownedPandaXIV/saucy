using System;
using System.Collections.Generic;
using System.Numerics;

namespace Saucy.ChocoboRacing;

// Plans the inside line through each corner ahead of time.
// Each track is profiled once: every Step yalms along the middle lane, the lane that is shortest over the next Window
// yalms is the inside of the corner there. While racing, the chocobo moves over early enough to be on the inside when
// the corner starts, stays there until the corner ends, and only then heads for the next corner.
internal static class ChocoboRaceCorners
{
    private const float Step = 2f;               // yalms between profile samples along the middle lane
    private const int WindowSamples = 6;         // 12 yalms: the stretch each sample measures the lanes over
    private const float MinBend = 0.6f;          // yalms the inside lane must save over the window to count as a corner
    private const int MaxGapSamples = 2;         // straight bits this short inside one corner are joined up
    private const int MinCornerSamples = 3;      // corners shorter than 6 yalms are ignored
    private const float LookAhead = 100f;        // yalms ahead to look for the next corner
    private const float SwitchBeforeEnd = 6f;    // yalms before a corner ends at which the next corner may be set up
    private const float TurnAcceleration = 3.4f; // yalms/s², the driver's figure from race logs
    private const float ReleaseSeconds = 0.8f;   // the slide after letting go of a turn
    private const float LeadMargin = 4f;         // yalms of spare room when setting up for a corner
    private const float DefaultSpeed = 11f;      // yalms/s, from race logs; used until the chocobo's speed is measured
    private const int SearchSegments = 90;       // lane segments searched ahead of the last match when profiling
    private const float PassLookAhead = 20f;     // yalms ahead a corner counts when choosing which side to pass on
    private const float MaxWidthChange = 0.3f;   // the share the track may widen or narrow over a window and still be a corner

    private static readonly Dictionary<List<List<Vector3>>, int[]> Profiles = [];

    private static Vector3? lastPosition;
    private static long lastPositionAt;
    private static float speed = DefaultSpeed;

    public static float Speed => speed; // yalms/s, smoothed

    public static string Reason { get; private set; } = "";

    public static void Reset()
    {
        lastPosition = null;
        lastPositionAt = 0;
        speed = DefaultSpeed;
        Reason = "";
    }

    // Call once per frame while racing, to keep the chocobo's ground speed.
    public static void TrackSpeed(Vector3 position)
    {
        var now = Environment.TickCount64;
        if (lastPosition is { } last && now > lastPositionAt)
        {
            var dt = (now - lastPositionAt) / 1000f;
            if (dt is > 0.02f and < 1f)
            {
                var moved = new Vector2(position.X - last.X, position.Z - last.Z).Length() / dt;
                if (moved < 40f)
                {
                    speed = speed * 0.9f + moved * 0.1f;
                }
            }
        }

        lastPosition = position;
        lastPositionAt = now;
    }

    // The lane to aim for, or -1 to hold course.
    public static int GetTargetLane(List<List<Vector3>> lanes, Vector3 position, float lateral, float laneWidth)
    {
        var profile = GetProfile(lanes);
        if (profile.Length == 0)
        {
            Reason = "Holding course";
            return -1;
        }

        var middle = lanes[lanes.Count / 2];
        var k = Math.Clamp((int)(ChocoboRaceTrack.GetDistanceAlong(middle, position) / Step), 0, profile.Length - 1);
        var last = Math.Min(profile.Length - 1, k + (int)(LookAhead / Step));
        var current = profile[k];

        var searchFrom = k;
        if (current >= 0)
        {
            var end = k;
            while (end <= last && profile[end] == current)
            {
                end++;
            }

            searchFrom = end;
            var remaining = (end - k) * Step;
            var next = FindCorner(profile, end, last);
            if (remaining > SwitchBeforeEnd || next < 0 || profile[next] == current ||
                (next - k) * Step > Lead(lanes, profile[next], position, lateral, laneWidth))
            {
                Reason = $"Taking the inside of the corner (lane {current + 1})";
                return current;
            }

            Reason = $"Setting up for the next corner (lane {profile[next] + 1})";
            return profile[next];
        }

        var corner = FindCorner(profile, searchFrom, last);
        if (corner >= 0 && (corner - k) * Step <= Lead(lanes, profile[corner], position, lateral, laneWidth))
        {
            Reason = $"Setting up for the corner (lane {profile[corner] + 1})";
            return profile[corner];
        }

        Reason = "Holding course";
        return -1;
    }

    // The inside lane of the corner the chocobo is in or about to enter (within PassLookAhead yalms), or -1.
    public static int GetCornerLane(List<List<Vector3>> lanes, Vector3 position)
    {
        var profile = GetProfile(lanes);
        if (profile.Length == 0)
        {
            return -1;
        }

        var middle = lanes[lanes.Count / 2];
        var k = Math.Clamp((int)(ChocoboRaceTrack.GetDistanceAlong(middle, position) / Step), 0, profile.Length - 1);
        var corner = FindCorner(profile, k, Math.Min(profile.Length - 1, k + (int)(PassLookAhead / Step)));
        return corner >= 0 ? profile[corner] : -1;
    }

    private static int FindCorner(int[] profile, int from, int to)
    {
        for (var j = from; j <= to; j++)
        {
            if (profile[j] >= 0)
            {
                return j;
            }
        }

        return -1;
    }

    // How far before a corner to start moving over: the time to cross to the lane, at the chocobo's speed.
    private static float Lead(List<List<Vector3>> lanes, int lane, Vector3 position, float lateral, float laneWidth)
    {
        var across = MathF.Abs(ChocoboRaceTrack.GetLaneLateral(lanes, lane, position) - lateral) * laneWidth;
        var seconds = 2f * MathF.Sqrt(across / TurnAcceleration) + ReleaseSeconds;
        return Math.Max(speed, 5f) * seconds + LeadMargin;
    }

    private static int[] GetProfile(List<List<Vector3>> lanes)
    {
        if (Profiles.TryGetValue(lanes, out var profile))
        {
            return profile;
        }

        try
        {
            profile = BuildProfile(lanes);
        }
        catch (Exception e)
        {
            Svc.Log.Error(e, "[ChocoboRacing] Could not profile the corners");
            profile = [];
        }

        Profiles[lanes] = profile;
        return profile;
    }

    private static int[] BuildProfile(List<List<Vector3>> lanes)
    {
        if (lanes.Count < 2)
        {
            return [];
        }

        var middle = lanes[lanes.Count / 2];
        var middleCumulative = Cumulate(middle);
        var samples = (int)(middleCumulative[^1] / Step) + 1;
        if (samples <= WindowSamples)
        {
            return [];
        }

        // How far along each lane is level with each sample point of the middle lane.
        var along = new float[lanes.Count][];
        var cumulatives = new float[lanes.Count][];
        for (var i = 0; i < lanes.Count; i++)
        {
            var lane = lanes[i];
            var cumulative = cumulatives[i] = Cumulate(lane);
            along[i] = new float[samples];
            var cursor = -1;
            for (var k = 0; k < samples; k++)
            {
                var point = PointAlong(middle, middleCumulative, k * Step);
                (along[i][k], cursor) = Project(lane, cumulative, point, cursor);
            }
        }

        var profile = new int[samples];
        for (var k = 0; k < samples; k++)
        {
            profile[k] = -1;
            if (k + WindowSamples >= samples)
            {
                continue;
            }

            var shortest = -1;
            var min = float.MaxValue;
            var max = float.MinValue;
            var valid = true;
            for (var i = 0; i < lanes.Count; i++)
            {
                var length = along[i][k + WindowSamples] - along[i][k];
                if (length <= 0f || length > WindowSamples * Step * 2f)
                {
                    valid = false; // a lane jumped to another part of the course
                    break;
                }

                if (length < min)
                {
                    min = length;
                    shortest = i;
                }

                max = Math.Max(max, length);
            }

            // Where the lanes spread apart or come together (the Costa del Sol finish), their lengths differ without any
            // bend, so that is not a corner.
            if (valid && max - min >= MinBend && !IsFanning(lanes, cumulatives, along, k))
            {
                profile[k] = shortest;
            }
        }

        // Join short straight bits inside one corner, then drop corners too short to matter.
        for (var k = 0; k < samples; k++)
        {
            if (profile[k] >= 0 || k == 0 || profile[k - 1] < 0)
            {
                continue;
            }

            var end = k;
            while (end < samples && profile[end] < 0)
            {
                end++;
            }

            if (end < samples && end - k <= MaxGapSamples && profile[end] == profile[k - 1])
            {
                for (var j = k; j < end; j++)
                {
                    profile[j] = profile[k - 1];
                }
            }
        }

        for (var k = 0; k < samples;)
        {
            var end = k;
            while (end < samples && profile[end] == profile[k])
            {
                end++;
            }

            if (profile[k] >= 0 && end - k < MinCornerSamples)
            {
                for (var j = k; j < end; j++)
                {
                    profile[j] = -1;
                }
            }

            k = end;
        }

        return profile;
    }

    private static bool IsFanning(List<List<Vector3>> lanes, float[][] cumulatives, float[][] along, int k)
    {
        var first = lanes[0];
        var last = lanes[^1];
        var firstCumulative = cumulatives[0];
        var lastCumulative = cumulatives[^1];
        float Width(int sample)
        {
            var a = PointAlong(first, firstCumulative, along[0][sample]);
            var b = PointAlong(last, lastCumulative, along[^1][sample]);
            return new Vector2(b.X - a.X, b.Z - a.Z).Length();
        }

        var start = Width(k);
        var end = Width(k + WindowSamples);
        return MathF.Abs(end - start) > MaxWidthChange * Math.Max(Math.Min(start, end), 1f);
    }

    private static float[] Cumulate(List<Vector3> lane)
    {
        var cumulative = new float[lane.Count];
        for (var i = 1; i < lane.Count; i++)
        {
            cumulative[i] = cumulative[i - 1] + Vector3.Distance(lane[i - 1], lane[i]);
        }

        return cumulative;
    }

    private static Vector3 PointAlong(List<Vector3> lane, float[] cumulative, float along)
    {
        var index = Array.BinarySearch(cumulative, along);
        if (index >= 0)
        {
            return lane[index];
        }

        index = ~index;
        if (index <= 0)
        {
            return lane[0];
        }

        if (index >= lane.Count)
        {
            return lane[^1];
        }

        var segment = cumulative[index] - cumulative[index - 1];
        return segment > 0f ? Vector3.Lerp(lane[index - 1], lane[index], (along - cumulative[index - 1]) / segment) : lane[index];
    }

    // Distance along the lane of the point nearest to `point`, searching near the last match so the lane is followed
    // in order and never jumps to another part of the course. A cursor of -1 searches the whole lane.
    private static (float Along, int Cursor) Project(List<Vector3> lane, float[] cumulative, Vector3 point, int cursor)
    {
        var from = cursor < 0 ? 0 : Math.Max(0, cursor - 2);
        var to = cursor < 0 ? lane.Count - 2 : Math.Min(lane.Count - 2, cursor + SearchSegments);
        var best = float.MaxValue;
        var bestAlong = cursor < 0 ? 0f : cumulative[cursor];
        var bestIndex = Math.Max(cursor, 0);
        for (var i = from; i <= to; i++)
        {
            var a = lane[i];
            var ab = lane[i + 1] - a;
            var lengthSquared = ab.LengthSquared();
            var t = lengthSquared > 0f ? Math.Clamp(Vector3.Dot(point - a, ab) / lengthSquared, 0f, 1f) : 0f;
            var distance = Vector3.DistanceSquared(point, a + ab * t);
            if (distance < best)
            {
                best = distance;
                bestIndex = i;
                bestAlong = cumulative[i] + MathF.Sqrt(lengthSquared) * t;
            }
        }

        return (bestAlong, bestIndex);
    }
}
