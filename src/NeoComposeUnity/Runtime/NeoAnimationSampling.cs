// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    internal enum AnimationEase
    {
        Step,
        Linear,
        InSine,
        OutSine,
        InOutSine,
        InQuad,
        OutQuad,
        InOutQuad,
        InBack,
        OutBack,
    }

    internal static class NeoAnimationSampling
    {
        internal const string RotationMemberId = "system_374be992-f9f8-464f-9f0e-257618fdc093";

        // A wrapping crop connects only authored keys inside its half-open
        // window. With fewer than two such keys the resolved pose holds.
        internal static bool TrySpan<T>(List<(int index, T value, AnimationEase ease)> keys,
            double position, NeoAnimationCropWindow window, bool wrap,
            out int left, out int right, out double t)
        {
            int LowerBound(double value, bool inclusive)
            {
                int low = 0, high = keys.Count;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    int index = keys[mid].index;
                    if (index < value || inclusive && index == value)
                        low = mid + 1;
                    else
                        high = mid;
                }
                return low;
            }
            t = 0;
            int first = wrap && window.Start > 0 ? LowerBound(window.Start, false) : 0;
            int end = wrap ? LowerBound(window.End, false) : keys.Count;
            right = Math.Clamp(LowerBound(position, true), first, end);
            left = right - 1;
            if (end - first < 2)
                return false;
            bool seam = left < first || right == end;
            if (seam)
            {
                if (!wrap)
                    return false;
                if (left < first)
                    position += window.Length;
                left = end - 1;
                right = first;
            }
            var a = keys[left];
            int span = keys[right].index - a.index + (seam ? window.Length : 0);
            if (a.ease == AnimationEase.Step || span <= 0)
                return false;
            t = Ease(a.ease, (position - a.index) / span);
            return true;
        }

        internal static AnimationEase Read(string[]? selection, AnimationEase fallback = AnimationEase.Step)
        {
            if (selection is null || selection.Length == 0)
                return fallback;
            return selection[0] switch
            {
                "system_52ba4ef6-7038-47db-9a9c-e14e943ff6e6" => AnimationEase.Step,
                "system_40bd3454-c962-4782-a758-f240f761fceb" => AnimationEase.Linear,
                "system_cb0975ea-44c9-41f2-94f6-bf61ab4594e2" => AnimationEase.InSine,
                "system_71ea1b1e-55ab-421b-bbb9-35847d2f45e9" => AnimationEase.OutSine,
                "system_f8169d28-d259-4471-9f0f-33748c407367" => AnimationEase.InOutSine,
                "system_130f0b54-d0dc-423a-84a0-67b4996844b7" => AnimationEase.InQuad,
                "system_05e4b34c-c3af-44ff-a33d-a6c1ffddb37a" => AnimationEase.OutQuad,
                "system_f13d698f-be38-4069-bc5b-97c760c01006" => AnimationEase.InOutQuad,
                "system_df31a58f-0ef4-4c3e-92e1-b2e5b2fd7186" => AnimationEase.InBack,
                "system_abc708b2-8927-473d-9830-94d791cbe51b" => AnimationEase.OutBack,
                _ => throw new InvalidOperationException($"Unknown NeoEase option '{selection[0]}'."),
            };
        }

        internal static double Ease(AnimationEase ease, double t)
        {
            double u = 1 - t;
            return ease switch
            {
                AnimationEase.Step => 0,
                AnimationEase.Linear => t,
                AnimationEase.InSine => 1 - Math.Cos(t * Math.PI / 2),
                AnimationEase.OutSine => Math.Sin(t * Math.PI / 2),
                AnimationEase.InOutSine => (1 - Math.Cos(t * Math.PI)) / 2,
                AnimationEase.InQuad => t * t,
                AnimationEase.OutQuad => 1 - u * u,
                AnimationEase.InOutQuad => t < 0.5 ? 2 * t * t : 1 - 2 * u * u,
                AnimationEase.InBack => t * t * (2.70158 * t - 1.70158),
                AnimationEase.OutBack => 1 - u * u * (2.70158 * u - 1.70158),
                _ => throw new ArgumentOutOfRangeException(nameof(ease)),
            };
        }

        internal static double Mix(double a, double b, double t, bool angle)
        {
            double delta = b - a;
            if (angle)
                delta -= 360 * Math.Floor((delta + 180) / 360);
            return a + delta * t;
        }

        internal static object? Blend(object? from, object? to, double t, bool angle)
        {
            float Channel(double a, double b) => (float)Math.Clamp(Mix(a, b, t, false), 0, 1);
            return (from, to) switch
            {
                (double a, double b) => Mix(a, b, t, false),
                (NeoVector3Value a, NeoVector3Value b) => new NeoVector3Value
                {
                    x = Mix(a.x, b.x, t, angle),
                    y = Mix(a.y, b.y, t, angle),
                    z = Mix(a.z, b.z, t, angle),
                },
                (NeoVector2Value a, NeoVector2Value b) => new NeoVector2Value
                {
                    x = Mix(a.x, b.x, t, false),
                    y = Mix(a.y, b.y, t, false),
                },
                (NeoColorValue a, NeoColorValue b) => new NeoColorValue
                {
                    r = Channel(a.r, b.r),
                    g = Channel(a.g, b.g),
                    b = Channel(a.b, b.b),
                    a = Channel(a.a, b.a),
                },
                _ => null,
            };
        }
    }

    internal readonly struct AnimationSample
    {
        internal readonly int Frame;
        internal readonly double Position;
        internal readonly bool Enter;
        internal readonly bool Wrap;
        internal readonly NeoAnimationCropWindow Window;
        internal readonly int Direction;
        internal readonly bool Restart;
        internal readonly bool Crossing;

        internal AnimationSample(int frame, double position, bool enter, bool wrap, NeoAnimationCropWindow window, int direction = 1, bool restart = false, bool crossing = true)
        {
            Frame = frame;
            Position = position;
            Enter = enter;
            Wrap = wrap;
            Window = window;
            Direction = direction;
            Restart = restart;
            Crossing = crossing;
        }
    }

    // Distances are measured in the owning clip's frame units. Each subtree
    // exposes only its nearest boundary, so a hitch visits nested and sibling
    // actions in time order without stepping every track at the fastest FPS.
    internal sealed class AnimationLane
    {
        private readonly Action<AnimationLane, AnimationSample> apply;
        internal double UntilNext = double.PositiveInfinity;
        internal bool Continuous;

        internal AnimationLane(Action<AnimationLane, AnimationSample> apply) => this.apply = apply;

        internal void Apply(AnimationSample sample)
        {
            UntilNext = double.PositiveInfinity;
            Continuous = false;
            apply(this, sample);
        }

        internal static AnimationLane Child(Func<NeoAnimationDefinition> resolve, int parentFps,
            int startFrame, int? offsetStart, int? offsetEnd, NeoPlayDirection direction, string label)
        {
            NeoAnimationDefinition? child = null;
            int last = -1;
            return new AnimationLane((lane, sample) =>
            {
                // Entering or leaving the active range is a clock transition.
                if (!sample.Crossing && last < 0)
                    return;
                if (sample.Frame < startFrame)
                {
                    child = null;
                    last = -1;
                    return;
                }
                var selected = sample.Enter || child == null ? resolve() : child;
                bool restart = selected != child || sample.Restart;
                child = selected;
                if (!NeoAnimationPlayback.TryCropWindow(child.Duration, offsetStart, offsetEnd, out var window))
                    return;
                bool wrap = sample.Wrap && startFrame == sample.Window.Start
                    && (long)window.Length * parentFps == (long)sample.Window.Length * child.FPS;
                double rate = NeoAnimationPlayback.ChildClipContentFrameRate(child.FPS, parentFps, label);
                double offset = (sample.Position - startFrame) * rate;
                if (wrap && offset < 0)
                    offset += window.Length;
                // A boundary can come through several conversions of FPS.
                double nearest = Math.Round(offset);
                if (Math.Abs(offset - nearest) < 1e-8)
                    offset = nearest;
                // Retracing into a shorter child enters at its last key, not
                // on the first render sample inside the held tail.
                if (offset < 0 || offset >= window.Length ||
                    (sample.Direction < 0 && last < 0 && !restart && offset > window.Length - 1))
                {
                    if (!sample.Crossing)
                        return;
                    last = -1;
                    if (sample.Direction > 0 && offset < 0)
                        lane.UntilNext = -offset / rate;
                    if (sample.Direction < 0 && offset > window.Length - 1)
                        lane.UntilNext = (offset - window.Length + 1) / rate;
                    return;
                }
                double next = sample.Direction > 0 ? Math.Floor(offset) + 1 : Math.Ceiling(offset) - 1;
                lane.UntilNext = Math.Abs(next - offset) / rate;
                bool reverse = direction == NeoPlayDirection.Reverse;
                int index = (int)Math.Floor(offset);
                int frame = reverse ? window.End - 1 - index : window.Start + index;
                double position = reverse ? window.End - 1 - offset : window.Start + offset;
                if (!wrap)
                    position = Math.Max(window.Start, position);
                restart |= last == -1;
                if (!restart && (!sample.Crossing || (sample.Direction < 0 && offset != nearest)))
                    frame = last;
                bool crossed = restart || last != frame;
                last = frame;
                if (crossed || sample.Enter || child.NeedsSampling || sample.Crossing && double.IsFinite(child.UntilNext))
                {
                    child.Apply(new AnimationSample(frame, position, crossed || sample.Enter, wrap, window,
                        reverse ? -sample.Direction : sample.Direction, restart, sample.Crossing), true, fireActions: crossed);
                }
                lane.Continuous = child.NeedsSampling;
                lane.UntilNext = Math.Min(lane.UntilNext, child.UntilNext / rate);
            });
        }
    }

    internal sealed partial class NeoAnimationCompiledWrite
    {
        private Dictionary<string, AnimationEase>? easing;

        internal static void BindEasing(NeoMemberClass owner, List<NeoAnimationCompiledWrite> writes, int start, string clip, int frame)
        {
            if (!owner.TryGet("Easing", out NeoMemberList? entries))
                return;
            foreach (NeoMember item in entries)
            {
                if (item is not NeoMemberClass entry || !entry.TryGet("Path", out NeoMemberString? name)
                    || name.value?.value is not string key || !entry.TryGet("Ease", out NeoMemberEnum? option))
                    throw new InvalidOperationException($"Clip '{clip}' frame {frame}: easing entry needs a Path and Ease.");
                bool matched = false;
                for (int i = start; i < writes.Count; i++)
                {
                    var write = writes[i];
                    string leaf = string.Join(".", write.path);
                    if (key != leaf && !key.StartsWith(leaf + ".", StringComparison.Ordinal))
                        continue;
                    string field = key == leaf ? "" : key.Substring(leaf.Length + 1);
                    if (field.Length > 0 && (write.fields != null
                        ? IndexOfField(write.fields, field) < 0
                        : !Array.Exists(NeoAnimationLeafFields.LegalKeys(NeoAnimationLeafFields.KindOf(write.ResolveLeafNode().member)), k => k == field)))
                        continue;
                    matched = true;
                    write.easing ??= new(StringComparer.Ordinal);
                    if (!write.easing.TryAdd(field, NeoAnimationSampling.Read(option.Selected())))
                        throw new InvalidOperationException($"Clip '{clip}' frame {frame}: duplicate easing for '{key}'.");
                }
                if (!matched)
                    throw new InvalidOperationException($"Clip '{clip}' frame {frame}: easing path '{key}' has no matching write.");
            }
        }

        // Group component keys once. In particular a whole Position key and a
        // later Position.x key share a channel, independent of y and z.
        internal sealed class Curve
        {
            private readonly NeoAnimationCompiledWrite target;
            private readonly NeoAnimationLeafKind kind;
            private readonly bool rotation;
            private readonly Dictionary<string, List<(int index, double? value, AnimationEase ease)>> channels = new();
            private readonly List<NeoAnimationLeafFieldValue> sample = new(8);
            private NeoAnimationCompiledWrite? whole;
            private NeoAnimationCompiledWrite? partial;
            private MemberValue? baseRow;

            private Curve(NeoAnimationCompiledWrite target)
            {
                this.target = target;
                var member = target.ResolveLeafNode().member;
                kind = NeoAnimationLeafFields.KindOf(member);
                rotation = member.id == NeoAnimationSampling.RotationMemberId;
            }

            internal static Dictionary<string, Curve>? Compile(IReadOnlyDictionary<int, NeoAnimationCompiledWrite[]> frames)
            {
                Dictionary<string, Curve>? curves = null;
                foreach (var writes in frames.Values)
                {
                    foreach (var write in writes)
                    {
                        if (write.easing is null || !write.easing.Values.Any(ease => ease != AnimationEase.Step))
                            continue;
                        curves ??= new();
                        if (!curves.ContainsKey(write.PathKey))
                            curves.Add(write.PathKey, new Curve(write));
                    }
                }
                if (curves is null)
                    return null;
                var indices = new List<int>(frames.Keys);
                indices.Sort();
                foreach (int index in indices)
                    foreach (var write in frames[index])
                        if (curves.TryGetValue(write.PathKey, out var curve))
                            curve.Add(write);
                return curves;
            }

            private void Add(NeoAnimationCompiledWrite write)
            {
                if (kind == NeoAnimationLeafKind.None)
                {
                    if (target.ResolveLeafNode().member is FloatMember)
                        Key("", write.payload?.value as double?);
                    return;
                }
                if (NeoAnimationLeafFields.RequiresIntegerComponents(kind))
                    return;
                if (write.fields != null)
                {
                    foreach (var field in write.fields)
                        Key(field.Key, field.Number);
                    return;
                }
                foreach (string key in NeoAnimationLeafFields.LegalKeys(kind))
                {
                    Key(key, (write.payload?.value, key) switch
                    {
                        (NeoVector2Value v, "x") => v.x,
                        (NeoVector2Value v, "y") => v.y,
                        (NeoVector3Value v, "z") => v.z,
                        (NeoColorValue c, "r") => c.r,
                        (NeoColorValue c, "g") => c.g,
                        (NeoColorValue c, "b") => c.b,
                        (NeoColorValue c, "a") => c.a,
                        _ => null,
                    });
                }
                void Key(string key, double? value)
                {
                    if (!channels.TryGetValue(key, out var keys))
                        channels.Add(key, keys = new());
                    var ease = AnimationEase.Step;
                    if (write.easing != null && !write.easing.TryGetValue(key, out ease))
                        write.easing.TryGetValue("", out ease);
                    // Multiple selectors can land on the same component.
                    // Both sides of the interval must see its final value.
                    if (keys.Count > 0 && keys[^1].index == write.frameIndex)
                        keys.RemoveAt(keys.Count - 1);
                    keys.Add((write.frameIndex, value, ease));
                }
            }

            // A resolved frame may contain both a whole-leaf fallback and
            // subsequent partial writes. Fold the sampled fields into that pose
            // before notifying scripts, so they never see an intermediate snap.
            internal static void ApplyPose(Dictionary<string, Curve>? curves, NeoAnimationCompiledWrite[]? writes, AnimationSample time)
            {
                if (writes != null)
                {
                    foreach (var write in writes)
                    {
                        if (curves == null || !curves.TryGetValue(write.PathKey, out var curve))
                            write.Apply();
                        else if (write.IsFieldWrite)
                            curve.partial = curve.partial?.MergedWith(write) ?? write;
                        else
                        {
                            curve.whole = write;
                            curve.partial = null;
                        }
                    }
                }
                if (curves != null)
                    foreach (var curve in curves.Values)
                        curve.Apply(time);
            }

            private void Apply(AnimationSample time)
            {
                var basis = whole;
                var fields = partial;
                whole = partial = null;
                sample.Clear();
                if (fields?.fields != null)
                    sample.AddRange(fields.fields);
                foreach (var pair in channels)
                {
                    var keys = pair.Value;
                    if (!NeoAnimationSampling.TrySpan(keys, time.Position, time.Window, time.Wrap, out int left, out int right, out double t))
                        continue;
                    var a = keys[left];
                    var b = keys[right];
                    if (!a.value.HasValue || !b.value.HasValue)
                        continue;
                    double value = NeoAnimationSampling.Mix(a.value.Value, b.value.Value, t, rotation);
                    if (kind == NeoAnimationLeafKind.None)
                    {
                        Write(value);
                        return;
                    }
                    if (kind == NeoAnimationLeafKind.Color)
                        value = Math.Clamp(value, 0, 1);
                    sample.Add(NeoAnimationLeafFieldValue.OfNumber(pair.Key, value));
                }
                if (sample.Count == (fields?.fields?.Count ?? 0))
                {
                    basis?.Apply();
                    fields?.Apply();
                    return;
                }
                MemberValue? row = target.ReadCurrentLeafRow();
                if (basis != null)
                {
                    switch (basis.payload?.value)
                    {
                        case NeoVector3Value v:
                            baseRow ??= new Vector3MemberValue();
                            ((Vector3MemberValue)baseRow).value = v;
                            break;
                        case NeoVector2Value v:
                            baseRow ??= new Vector2MemberValue();
                            ((Vector2MemberValue)baseRow).value = v;
                            break;
                        case NeoColorValue c:
                            baseRow ??= new ColorMemberValue();
                            ((ColorMemberValue)baseRow).value = c;
                            break;
                        default:
                            basis.Apply();
                            return;
                    }
                    row = baseRow;
                }
                if (NeoAnimationLeafFields.Compose(kind, sample, row, out _) is object result)
                    Write(result);
            }

            private void Write(object value) => NeoAnimationCompiler.WriteMember(target.client, target.writableParent, target.writableKey, NeoValueWritePayload.FromValue(value));
        }
    }
}
