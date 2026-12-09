using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Decides when to render an ASS track for SUP output: every event boundary, plus one shared frame grid while
///     anything on screen can change by itself.
/// </summary>
/// <remarks>
///     Overlapping animations sampled on their own grids interleave into many display sets a second, each a full
///     bitmap. One grid caps that at the frame rate, and libass's change detection then drops the frames in which
///     nothing moved.
/// </remarks>
internal sealed class SupTimeline
{
    // Override tags in the order ass_parse_tags tests them. A tag is the first entry its name starts with, so \fad
    // must be told apart from \fax and \k from \kt the same way libass does.
    private static readonly string[] _tagOrder =
    [
        "xbord", "ybord", "xshad", "yshad", "fax", "fay", "iclip", "blur", "fscx", "fscy", "fsc", "fsp", "fs", "bord",
        "move", "frx", "fry", "frz", "fr", "fn", "alpha", "an", "a", "pos", "fade", "fad", "org", "t", "clip", "c",
        "1c", "2c", "3c", "4c", "1a", "2a", "3a", "4a", "r", "be", "b", "i", "kt", "kf", "K", "ko", "k", "shad", "s",
        "u", "pbo", "p", "q", "fe"
    ];

    private readonly List<long> _boundaries = [];
    private readonly List<(long Start, long End, long EventEnd)> _animated = [];

    /// <summary>How an event's rendering can change while it is on screen.</summary>
    internal enum Animation
    {
        /// <summary>The event looks the same for its whole duration.</summary>
        None,

        /// <summary>Only a <c>\fad</c> fade at its start and end changes it.</summary>
        Fade,

        /// <summary>It can change at any time while it is shown.</summary>
        Continuous
    }

    /// <summary>Gets the number of events that are ever shown.</summary>
    internal int EventCount { get; private set; }

    /// <summary>Gets the end of the last event, in milliseconds.</summary>
    internal long EndMs { get; private set; }

    /// <summary>Adds one event as libass parsed it.</summary>
    /// <param name="startMs">The start time.</param>
    /// <param name="durationMs">The duration; an event of no duration is never shown.</param>
    /// <param name="effect">The UTF-8 Effect column.</param>
    /// <param name="text">The UTF-8 Text column.</param>
    internal void AddEvent(long startMs, long durationMs, ReadOnlySpan<byte> effect, ReadOnlySpan<byte> text)
    {
        if (durationMs <= 0)
        {
            return;
        }

        var endMs = startMs + durationMs;
        EventCount++;
        EndMs = EventCount == 1 ? endMs : Math.Max(EndMs, endMs);
        _boundaries.Add(startMs);
        _boundaries.Add(endMs);
        switch (Classify(effect, text, out var fadeIn, out var fadeOut))
        {
            case Animation.Continuous:
                _animated.Add((startMs, endMs, endMs));
                break;
            case Animation.Fade:
                if (fadeIn > 0)
                {
                    _animated.Add((startMs, Math.Min(startMs + fadeIn, endMs), endMs));
                }

                if (fadeOut > 0)
                {
                    _animated.Add((Math.Max(endMs - fadeOut, startMs), endMs, endMs));
                }

                break;
        }
    }

    /// <summary>Builds the sorted, distinct render times.</summary>
    /// <param name="frameRate">The frames per second of the shared grid.</param>
    /// <returns>Times in milliseconds, none negative.</returns>
    internal List<long> BuildTimePoints(int frameRate)
    {
        _boundaries.Sort();
        var boundaries = new List<long>(_boundaries.Count);
        foreach (var time in _boundaries.Select(boundary => Math.Max(boundary, 0)))
        {
            if (boundaries.Count == 0 || boundaries[^1] != time)
            {
                boundaries.Add(time);
            }
        }

        // A window that ends before its event also takes the first grid frame after it, so the settled state of a
        // fade is shown. A frame closer than half a frame to a boundary is left out: the boundary is rendered
        // anyway, and keeping both would show one of them for a millisecond or two.
        var frameMs = 1000.0 / frameRate;
        var settle = (long)Math.Ceiling(frameMs);
        var points = new List<long>(boundaries);
        _animated.Sort();
        var index = 0;
        while (index < _animated.Count)
        {
            var (start, end, eventEnd) = _animated[index++];
            AddSettledState(points, end, eventEnd);
            end = Math.Min(end + settle, eventEnd);
            while (index < _animated.Count && _animated[index].Start <= end)
            {
                var next = _animated[index++];
                AddSettledState(points, next.End, next.EventEnd);
                end = Math.Max(end, Math.Min(next.End + settle, next.EventEnd));
            }

            start = Math.Max(start, 0);
            for (var frame = (start * frameRate / 1000) + 1; ; frame++)
            {
                var time = frame * 1000 / frameRate;
                if (time >= end)
                {
                    break;
                }

                if (time > start && DistanceToNearest(boundaries, time) * 2.0 >= frameMs)
                {
                    points.Add(time);
                }
            }
        }

        points.Sort();
        var distinct = 0;
        for (var i = 0; i < points.Count; i++)
        {
            if (distinct == 0 || points[distinct - 1] != points[i])
            {
                points[distinct++] = points[i];
            }
        }

        points.RemoveRange(distinct, points.Count - distinct);
        return points;
    }

    // A window that ends before its event, such as a fade-in, is rendered at its exact end. The grid frame after it can
    // fall within half a frame of an earlier boundary and be left out, and the boundary shows the window unfinished, so
    // without this the last step of the fade could stay on screen until the next boundary.
    private static void AddSettledState(List<long> points, long windowEnd, long eventEnd)
    {
        if (windowEnd < eventEnd && windowEnd > 0)
        {
            points.Add(windowEnd);
        }
    }

    /// <summary>
    ///     Classifies how an event changes over time, by the Effect column libass applies and the time-dependent
    ///     override tags ass_parse_tags knows: <c>\move</c>, <c>\fad</c>, <c>\fade</c>, <c>\t</c> and the karaoke tags
    ///     <c>\k</c>, <c>\K</c>, <c>\kf</c>, <c>\ko</c> and <c>\kt</c>. <c>\org</c> alone only moves the rotation
    ///     origin, so it does not animate.
    /// </summary>
    /// <param name="effect">The UTF-8 Effect column.</param>
    /// <param name="text">The UTF-8 Text column.</param>
    /// <param name="fadeIn">For <see cref="Animation.Fade"/>, the fade-in length in milliseconds.</param>
    /// <param name="fadeOut">For <see cref="Animation.Fade"/>, the fade-out length in milliseconds.</param>
    /// <returns>How the event changes.</returns>
    internal static Animation Classify(ReadOnlySpan<byte> effect, ReadOnlySpan<byte> text, out int fadeIn, out int fadeOut)
    {
        fadeIn = fadeOut = 0;

        // ass_apply_transition_effects matches these prefixes exactly, semicolon and case included.
        if (effect.StartsWith("Banner;"u8) || effect.StartsWith("Scroll up;"u8) || effect.StartsWith("Scroll down;"u8))
        {
            return Animation.Continuous;
        }

        var result = Animation.None;
        while (true)
        {
            // libass only parses tags in a {...} block that is closed.
            var open = text.IndexOf((byte)'{');
            if (open < 0)
            {
                break;
            }

            var close = text[(open + 1)..].IndexOf((byte)'}');
            if (close < 0)
            {
                break;
            }

            var block = text.Slice(open + 1, close);
            text = text[(open + close + 2)..];
            for (var slash = block.IndexOf((byte)'\\'); slash >= 0; slash = NextSlash(block, slash))
            {
                var name = block[(slash + 1)..].TrimStart(" \t"u8);
                switch (MatchTag(name))
                {
                    case "fad" or "fade" when TryReadFade(name, out var fadeInMs, out var fadeOutMs):
                        fadeIn = Math.Max(fadeIn, fadeInMs);
                        fadeOut = Math.Max(fadeOut, fadeOutMs);
                        result = Animation.Fade;
                        break;
                    case "fad" or "fade" or "move" or "t" or "kt" or "kf" or "K" or "ko" or "k":
                        fadeIn = fadeOut = 0;
                        return Animation.Continuous;
                }
            }
        }

        return result;
    }

    private static int NextSlash(ReadOnlySpan<byte> block, int slash)
    {
        var next = block[(slash + 1)..].IndexOf((byte)'\\');
        return next < 0 ? -1 : slash + 1 + next;
    }

    private static string? MatchTag(ReadOnlySpan<byte> name)
    {
        foreach (var tag in _tagOrder)
        {
            if (name.Length >= tag.Length && IsPrefix(name, tag))
            {
                return tag;
            }
        }

        return null;
    }

    private static bool IsPrefix(ReadOnlySpan<byte> name, string tag)
    {
        for (var i = 0; i < tag.Length; i++)
        {
            if (name[i] != tag[i])
            {
                return false;
            }
        }

        return true;
    }

    // Reads \fad(in,out). Anything else, such as the seven-argument \fade or arguments libass would read
    // differently, is left for the caller to treat as a continuous animation.
    private static bool TryReadFade(ReadOnlySpan<byte> name, out int fadeIn, out int fadeOut)
    {
        fadeIn = fadeOut = 0;
        var open = name.IndexOfAny((byte)'(', (byte)'\\');
        if (open < 0 || name[open] != '(')
        {
            return false;
        }

        var args = name[(open + 1)..];
        var close = args.IndexOfAny((byte)')', (byte)'\\');
        if (close < 0 || args[close] != ')')
        {
            return false;
        }

        args = args[..close];
        var comma = args.IndexOf((byte)',');
        return comma >= 0
            && TryReadMilliseconds(args[..comma], out fadeIn)
            && TryReadMilliseconds(args[(comma + 1)..], out fadeOut);
    }

    private static bool TryReadMilliseconds(ReadOnlySpan<byte> arg, out int value)
    {
        value = 0;
        arg = arg.Trim(" \t"u8);
        if (arg.IsEmpty || arg.Length > 9)
        {
            return false;
        }

        foreach (var digit in arg)
        {
            if (digit is < (byte)'0' or > (byte)'9')
            {
                return false;
            }

            value = (value * 10) + (digit - '0');
        }

        return true;
    }

    private static long DistanceToNearest(List<long> sorted, long value)
    {
        var index = sorted.BinarySearch(value);
        if (index >= 0)
        {
            return 0;
        }

        index = ~index;
        var distance = long.MaxValue;
        if (index < sorted.Count)
        {
            distance = sorted[index] - value;
        }

        if (index > 0)
        {
            distance = Math.Min(distance, value - sorted[index - 1]);
        }

        return distance;
    }
}
