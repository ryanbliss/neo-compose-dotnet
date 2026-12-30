// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NeoCompose.Runtime
{
    public enum NeoPlayMode
    {
        Repeat,
        Boomerang,
    }

    /// <summary>
    /// Playback order — the one direction type game code sees, at both
    /// altitudes: the root call site (<c>PlayOnce</c>, <c>PlayLoop</c>, and
    /// their async / fixed-loop siblings) and an authored track row's
    /// <c>Direction</c> member. The P48 §2.1 system enum has contract ids, so
    /// its generated enum would be byte-identical in every project; the SDK
    /// ships that exact shape once instead, and codegen skips emitting it.
    /// The body below must stay identical to what the generator would emit —
    /// the web repo's sdk-runtime-enums binding pins the ids and member names.
    /// (<c>Backward</c> was renamed <c>Reverse</c> so the authored vocabulary
    /// and the C# vocabulary are the same word.)
    /// </summary>
    [NeoEnum(typeof(NeoPlayDirectionOptions))]
    public enum NeoPlayDirection
    {
        Forward = 0,
        Reverse = 1,
    }

    /// <summary>
    /// Converts <see cref="NeoPlayDirection"/> to and from the option ids Neo
    /// stores.
    /// </summary>
    public static class NeoPlayDirectionOptions
    {
        public static NeoPlayDirection FromOptionId(string optionId)
        {
            return optionId switch
            {
                "system_2e4ca40e-f305-49c6-a91b-b99d56239ba0" => NeoPlayDirection.Forward,
                "system_6478d195-3905-48db-befe-d276eb5478f0" => NeoPlayDirection.Reverse,
                _ => NeoUndeclaredEnumOptions<NeoPlayDirection>.FromOptionId(optionId),
            };
        }

        public static string OptionId(this NeoPlayDirection value)
        {
            return value switch
            {
                NeoPlayDirection.Forward => "system_2e4ca40e-f305-49c6-a91b-b99d56239ba0",
                NeoPlayDirection.Reverse => "system_6478d195-3905-48db-befe-d276eb5478f0",
                _ => NeoUndeclaredEnumOptions<NeoPlayDirection>.OptionId(value),
            };
        }

        public static string[] ToOptionIds(IEnumerable<NeoPlayDirection>? options)
        {
            if (options is null)
                return Array.Empty<string>();
            var ids = new List<string>();
            foreach (var option in options)
                ids.Add(option.OptionId());
            return ids.ToArray();
        }

        public static bool IsKnown(string optionId)
        {
            return optionId switch
            {
                "system_2e4ca40e-f305-49c6-a91b-b99d56239ba0" => true,
                "system_6478d195-3905-48db-befe-d276eb5478f0" => true,
                _ => false,
            };
        }

        public static string TextId(this NeoPlayDirection value)
        {
            return value switch
            {
                NeoPlayDirection.Forward => "Forward",
                NeoPlayDirection.Reverse => "Reverse",
                _ => value.OptionId(),
            };
        }

        public static string Text(this NeoPlayDirection value, NeoClient? client = null)
        {
            return client is null ? value.TextId() : client.Localization.ResolveText(value.TextId());
        }
    }

    /// <summary>
    /// Controls how often an animation selector delegate is evaluated. The
    /// contract ids mirror the authored system enum so generated projects use
    /// this SDK-owned type consistently.
    /// </summary>
    [NeoEnum(typeof(NeoSelectorRefreshKindOptions))]
    public enum NeoSelectorRefreshKind
    {
        OnLoad = 575086551,
        PerFrame = 1485813219,
    }

    /// <summary>
    /// Converts <see cref="NeoSelectorRefreshKind"/> to and from the option
    /// ids Neo stores.
    /// </summary>
    public static class NeoSelectorRefreshKindOptions
    {
        public static NeoSelectorRefreshKind FromOptionId(string optionId)
        {
            return optionId switch
            {
                "system_88c5d17a-b73e-47a1-a96e-4ebe16e6d200" => NeoSelectorRefreshKind.OnLoad,
                "system_dc350ac4-de4b-4d1c-9b46-097dc5b4180f" => NeoSelectorRefreshKind.PerFrame,
                _ => NeoUndeclaredEnumOptions<NeoSelectorRefreshKind>.FromOptionId(optionId),
            };
        }

        public static string OptionId(this NeoSelectorRefreshKind value)
        {
            return value switch
            {
                NeoSelectorRefreshKind.OnLoad => "system_88c5d17a-b73e-47a1-a96e-4ebe16e6d200",
                NeoSelectorRefreshKind.PerFrame => "system_dc350ac4-de4b-4d1c-9b46-097dc5b4180f",
                _ => NeoUndeclaredEnumOptions<NeoSelectorRefreshKind>.OptionId(value),
            };
        }

        public static string[] ToOptionIds(IEnumerable<NeoSelectorRefreshKind>? options)
        {
            if (options is null)
                return Array.Empty<string>();
            var ids = new List<string>();
            foreach (var option in options)
                ids.Add(option.OptionId());
            return ids.ToArray();
        }

        public static bool IsKnown(string optionId)
        {
            return optionId switch
            {
                "system_88c5d17a-b73e-47a1-a96e-4ebe16e6d200" => true,
                "system_dc350ac4-de4b-4d1c-9b46-097dc5b4180f" => true,
                _ => false,
            };
        }

        public static string TextId(this NeoSelectorRefreshKind value)
        {
            return value switch
            {
                NeoSelectorRefreshKind.OnLoad => "OnLoad",
                NeoSelectorRefreshKind.PerFrame => "PerFrame",
                _ => value.OptionId(),
            };
        }

        public static string Text(this NeoSelectorRefreshKind value, NeoClient? client = null)
        {
            return client is null ? value.TextId() : client.Localization.ResolveText(value.TextId());
        }
    }

    internal interface INeoAnimationPlayer
    {
        string InstanceIdentity
        {
            get;
        }
        bool IsPlaying
        {
            get;
        }
        void Tick(float scaledDeltaTime);
        void StopFromCoordinator();
    }

    /// <summary>
    /// Per-target playback handle returned by generated animation-clip
    /// properties. A client coordinator enforces one active clip per target
    /// identity while the handle owns playback state and frame events.
    /// </summary>
    public sealed class NeoAnimationClip<T> : INeoAnimationPlayer
        where T : NeoGeneratedClassValue
    {
        private const int MaxFrameStepsPerTick = 10000;

        private readonly NeoAnimationCoordinator coordinator;
        private readonly Action preparePlayback;
        private readonly Action<int, bool> applyFrame;
        private readonly Dictionary<int, Action[]> frameEvents = new();
        private readonly double secondsPerFrame;
        private readonly int duration;
        private double elapsed;
        private double nextBoundary = 1;
        private float playbackSpeed = 1f;
        private readonly NeoAnimationDefinition? definition;
        private int step;
        private int initialStep;
        private int loopsRemaining;
        private bool isOnce;
        private bool isBoomerang;
        private bool hasTurned;
        private long playbackGeneration;
        private TaskCompletionSource<object?>? completion;
        private PlaybackCancellation? playbackCancellation;

        internal NeoAnimationClip(
            T target,
            string instanceIdentity,
            int fps,
            int duration,
            NeoAnimationCoordinator coordinator,
            Action<int>? applyFrame = null)
            : this(
                target,
                instanceIdentity,
                fps,
                duration,
                coordinator,
                preparePlayback: null,
                applyFrame is null ? null : (frame, _) => applyFrame(frame))
        {
        }

        internal NeoAnimationClip(
            T target,
            string instanceIdentity,
            int fps,
            int duration,
            NeoAnimationCoordinator coordinator,
            Action<int, bool>? applyFrame)
            : this(
                target,
                instanceIdentity,
                fps,
                duration,
                coordinator,
                preparePlayback: null,
                applyFrame)
        {
        }

        internal NeoAnimationClip(
            T target,
            string instanceIdentity,
            int fps,
            int duration,
            NeoAnimationCoordinator coordinator,
            Action? preparePlayback,
            Action<int, bool>? applyFrame, NeoAnimationDefinition? definition = null)
        {
            this.definition = definition;
            Target = target ?? throw new ArgumentNullException(nameof(target));
            if (string.IsNullOrWhiteSpace(instanceIdentity))
            {
                throw new ArgumentException(
                    "Animation instance identity cannot be empty.",
                    nameof(instanceIdentity));
            }
            if (fps < 1)
                throw new ArgumentOutOfRangeException(nameof(fps));
            if (duration < 1)
                throw new ArgumentOutOfRangeException(nameof(duration));
            this.coordinator = coordinator
                ?? throw new ArgumentNullException(nameof(coordinator));
            this.preparePlayback = preparePlayback ?? (() => { });
            this.applyFrame = applyFrame ?? ((_, _) => { });
            InstanceIdentity = instanceIdentity;
            this.duration = duration;
            FPS = fps;
            secondsPerFrame = 1d / fps;
            CurrentFrame = 0;
        }

        public T Target
        {
            get;
        }
        /// <summary>The clip's authored frames per second.</summary>
        public int FPS
        {
            get;
        }
        /// <summary>Positive time multiplier for this clip and its children.</summary>
        public float PlaybackSpeed
        {
            get => playbackSpeed;
            set
            {
                if (!(value > 0f) || float.IsInfinity(value))
                    throw new ArgumentOutOfRangeException(nameof(value));
                playbackSpeed = value;
            }
        }

        public bool IsPlaying
        {
            get; private set;
        }
        public bool IsPaused
        {
            get; private set;
        }
        public int CurrentFrame
        {
            get; private set;
        }

        public event Action? OnPlay;
        public event Action? OnPause;
        public event Action? OnResume;
        public event Action? OnStop;

        string INeoAnimationPlayer.InstanceIdentity => InstanceIdentity;
        bool INeoAnimationPlayer.IsPlaying => IsPlaying;
        internal string InstanceIdentity
        {
            get;
        }

        public void PlayLoop(
            NeoPlayMode mode = NeoPlayMode.Repeat,
            NeoPlayDirection direction = NeoPlayDirection.Forward)
        {
            Start(mode, direction, loops: -1, once: false, pendingCompletion: null);
        }

        public void PlayOnce(
            NeoPlayDirection direction = NeoPlayDirection.Forward)
        {
            Start(
                NeoPlayMode.Repeat,
                direction,
                loops: 1,
                once: true,
                pendingCompletion: null);
        }

        public Task PlayOnceAsync(
            NeoPlayDirection direction = NeoPlayDirection.Forward,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }
            return StartAsync(
                NeoPlayMode.Repeat,
                direction,
                loops: 1,
                once: true,
                cancellationToken);
        }

        public void PlayFixedLoop(
            int loopCount,
            NeoPlayMode mode = NeoPlayMode.Repeat,
            NeoPlayDirection direction = NeoPlayDirection.Forward)
        {
            ValidateLoopCount(loopCount);
            Start(mode, direction, loopCount, once: false, pendingCompletion: null);
        }

        public Task PlayFixedLoopAsync(
            int loopCount,
            NeoPlayMode mode = NeoPlayMode.Repeat,
            NeoPlayDirection direction = NeoPlayDirection.Forward,
            CancellationToken cancellationToken = default)
        {
            ValidateLoopCount(loopCount);
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }
            return StartAsync(
                mode,
                direction,
                loopCount,
                once: false,
                cancellationToken);
        }

        public void Pause()
        {
            if (!IsPlaying || IsPaused)
                return;
            IsPaused = true;
            OnPause?.Invoke();
        }

        public void Resume()
        {
            if (!IsPlaying || !IsPaused)
                return;
            IsPaused = false;
            OnResume?.Invoke();
        }

        public void Stop()
        {
            StopInternal(cancelTask: true);
        }

        public IDisposable AddFrameEvent(int frameIndex, Action handler)
        {
            if (frameIndex < 0 || frameIndex >= duration)
            {
                throw new ArgumentOutOfRangeException(nameof(frameIndex));
            }
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            if (!frameEvents.TryGetValue(frameIndex, out Action[]? handlers))
            {
                handlers = Array.Empty<Action>();
            }
            var added = new Action[handlers.Length + 1];
            Array.Copy(handlers, added, handlers.Length);
            added[handlers.Length] = handler;
            frameEvents[frameIndex] = added;
            return new NeoDisposableAction(() =>
            {
                if (!frameEvents.TryGetValue(frameIndex, out Action[]? current))
                    return;
                int removeIndex = Array.IndexOf(current, handler);
                if (removeIndex < 0)
                    return;
                if (current.Length == 1)
                {
                    frameEvents.Remove(frameIndex);
                    return;
                }
                var removed = new Action[current.Length - 1];
                if (removeIndex > 0)
                {
                    Array.Copy(current, 0, removed, 0, removeIndex);
                }
                if (removeIndex < current.Length - 1)
                {
                    Array.Copy(
                        current,
                        removeIndex + 1,
                        removed,
                        removeIndex,
                        current.Length - removeIndex - 1);
                }
                frameEvents[frameIndex] = removed;
            });
        }

        void INeoAnimationPlayer.Tick(float scaledDeltaTime) => Tick(scaledDeltaTime);

        internal void Tick(float scaledDeltaTime)
        {
            PlaybackCancellation? cancellation = playbackCancellation;
            if (cancellation?.IsCancellationRequested == true)
            {
                StopInternal(cancelTask: true);
                return;
            }
            if (!IsPlaying || IsPaused || scaledDeltaTime <= 0f)
                return;
            elapsed += (double)scaledDeltaTime * playbackSpeed;
            long generation = playbackGeneration;
            int steps = 0;
            double sampledAt = -1;
            while (IsPlaying && !IsPaused && playbackGeneration == generation)
            {
                double progress = elapsed / secondsPerFrame;
                if (progress < nextBoundary)
                {
                    if (progress > 0 && progress != sampledAt && definition?.NeedsSampling == true)
                        Sample(progress, crossing: false);
                    return;
                }
                if (nextBoundary < 1)
                {
                    sampledAt = nextBoundary;
                    Sample(sampledAt, crossing: true);
                }
                else
                {
                    elapsed -= secondsPerFrame;
                    sampledAt = -1;
                    AdvanceOneFrame();
                }
                if (playbackGeneration != generation)
                    return;
                if (IsPaused || ++steps >= MaxFrameStepsPerTick)
                {
                    elapsed = IsPaused && sampledAt > 0 ? sampledAt * secondsPerFrame : 0;
                    return;
                }
            }
        }

        // A finite repeat holds the final key on its last pass.
        private bool Wrap => !isOnce && !isBoomerang && loopsRemaining != 1;

        private void Sample(double fraction, bool crossing)
        {
            double position = CurrentFrame + step * fraction;
            if (!Wrap)
                position = Math.Max(0, position);
            definition!.Apply(new AnimationSample(CurrentFrame, position, false, Wrap,
                new NeoAnimationCropWindow(0, duration), step, crossing: crossing), false);
            // Render samples never advance or reschedule the event clock.
            if (crossing)
                ScheduleBoundary(fraction);
        }

        private void ScheduleBoundary(double fraction)
        {
            double next = fraction + (definition?.UntilNext ?? double.PositiveInfinity);
            nextBoundary = next >= 1 - 1e-9 ? 1 : next;
        }

        void INeoAnimationPlayer.StopFromCoordinator() =>
            StopInternal(cancelTask: true);

        private Task StartAsync(
            NeoPlayMode mode,
            NeoPlayDirection direction,
            int loops,
            bool once,
            CancellationToken cancellationToken)
        {
            var pending = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            long generation = Start(mode, direction, loops, once, pending);
            Task task = pending.Task;
            if (cancellationToken.CanBeCanceled)
            {
                var cancellation = new PlaybackCancellation(cancellationToken);
                if (IsPlaying && playbackGeneration == generation)
                {
                    playbackCancellation = cancellation;
                }
                else
                {
                    cancellation.Dispose();
                }
            }
            return task;
        }

        private long Start(
            NeoPlayMode mode,
            NeoPlayDirection direction,
            int loops,
            bool once,
            TaskCompletionSource<object?>? pendingCompletion)
        {
            if (!System.Enum.IsDefined(typeof(NeoPlayMode), mode))
            {
                throw new ArgumentOutOfRangeException(nameof(mode));
            }
            if (direction is not (NeoPlayDirection.Forward or NeoPlayDirection.Reverse))
            {
                throw new ArgumentOutOfRangeException(nameof(direction));
            }

            // A callback may start a newer playback while this request stops
            // the previous one. That newer request owns the handle.
            long generation = ++playbackGeneration;
            try
            {
                StopInternal(cancelTask: true);
                if (playbackGeneration != generation)
                {
                    pendingCompletion?.TrySetCanceled();
                    return generation;
                }
                preparePlayback();
                if (playbackGeneration != generation)
                {
                    pendingCompletion?.TrySetCanceled();
                    return generation;
                }
                elapsed = 0f;
                isOnce = once;
                isBoomerang = !once && mode == NeoPlayMode.Boomerang;
                loopsRemaining = loops;
                initialStep = direction == NeoPlayDirection.Forward ? 1 : -1;
                step = initialStep;
                hasTurned = false;
                CurrentFrame = direction == NeoPlayDirection.Forward ? 0 : duration - 1;
                IsPaused = false;
                IsPlaying = true;
                completion = pendingCompletion;
                // Publish this playback before stopping another clip: its
                // OnStop callback can supersede and cancel this request too.
                coordinator.Activate(this);
                if (IsPlaying && playbackGeneration == generation)
                    OnPlay?.Invoke();
                if (IsPlaying && playbackGeneration == generation)
                    EnterFrame(CurrentFrame, useResolvedState: direction == NeoPlayDirection.Reverse, restart: true);
            }
            catch
            {
                pendingCompletion?.TrySetCanceled();
                if (playbackGeneration == generation)
                    StopInternal(cancelTask: true);
                throw;
            }
            return generation;
        }

        private void AdvanceOneFrame()
        {
            if (duration == 1)
            {
                if (isOnce || CompleteLoop())
                    CompleteNaturally();
                else
                    EnterFrame(0, useResolvedState: true, restart: true);
                return;
            }

            if (isOnce)
            {
                int onceNext = CurrentFrame + step;
                if (onceNext < 0 || onceNext >= duration)
                {
                    CompleteNaturally();
                    return;
                }
                EnterFrame(onceNext, useResolvedState: step < 0);
                return;
            }

            if (!isBoomerang)
            {
                int repeatNext = CurrentFrame + step;
                if (repeatNext >= 0 && repeatNext < duration)
                {
                    EnterFrame(repeatNext, useResolvedState: step < 0);
                    return;
                }
                if (CompleteLoop())
                {
                    CompleteNaturally();
                    return;
                }
                EnterFrame(
                    initialStep > 0 ? 0 : duration - 1,
                    useResolvedState: true, restart: true);
                return;
            }

            int next = CurrentFrame + step;
            long generation = playbackGeneration;
            EnterFrame(next, useResolvedState: step < 0);
            if (!IsPlaying || playbackGeneration != generation)
                return;
            int farEnd = initialStep > 0 ? duration - 1 : 0;
            int startEnd = initialStep > 0 ? 0 : duration - 1;
            if (!hasTurned && next == farEnd)
            {
                hasTurned = true;
                step = -initialStep;
                return;
            }
            if (hasTurned && next == startEnd)
            {
                hasTurned = false;
                step = initialStep;
                if (CompleteLoop())
                    CompleteNaturally();
            }
        }

        private bool CompleteLoop()
        {
            if (loopsRemaining < 0)
                return false;
            loopsRemaining -= 1;
            return loopsRemaining == 0;
        }

        private void EnterFrame(int frameIndex, bool useResolvedState, bool restart = false)
        {
            CurrentFrame = frameIndex;
            if (definition is null)
                applyFrame(frameIndex, useResolvedState);
            else
            {
                int outgoing = isBoomerang && !restart && (frameIndex == 0 || frameIndex == duration - 1) ? -step : step;
                definition.Apply(new AnimationSample(frameIndex, frameIndex, true, Wrap,
                    new NeoAnimationCropWindow(0, duration), outgoing, restart), useResolvedState);
            }
            ScheduleBoundary(0);
            if (!frameEvents.TryGetValue(frameIndex, out Action[]? handlers))
                return;
            foreach (Action handler in handlers)
                handler();
        }

        private void CompleteNaturally()
        {
            if (!IsPlaying)
                return;
            IsPlaying = false;
            IsPaused = false;
            coordinator.Deactivate(this);
            PlaybackCancellation? cancellation = playbackCancellation;
            playbackCancellation = null;
            cancellation?.Dispose();
            TaskCompletionSource<object?>? pending = completion;
            completion = null;
            pending?.TrySetResult(null);
            OnStop?.Invoke();
        }

        private void StopInternal(bool cancelTask)
        {
            PlaybackCancellation? cancellation = playbackCancellation;
            playbackCancellation = null;
            cancellation?.Dispose();
            if (!IsPlaying)
            {
                if (cancelTask && completion is not null)
                {
                    completion.TrySetCanceled();
                    completion = null;
                }
                return;
            }
            IsPlaying = false;
            IsPaused = false;
            coordinator.Deactivate(this);
            TaskCompletionSource<object?>? pending = completion;
            completion = null;
            if (cancelTask)
                pending?.TrySetCanceled();
            OnStop?.Invoke();
        }

        private sealed class PlaybackCancellation : IDisposable
        {
            private readonly CancellationTokenRegistration registration;
            private int isCancellationRequested;

            internal PlaybackCancellation(CancellationToken cancellationToken)
            {
                registration = cancellationToken.Register(
                    static state =>
                    {
                        var cancellation = (PlaybackCancellation)state!;
                        Interlocked.Exchange(
                            ref cancellation.isCancellationRequested,
                            1);
                    },
                    this);
            }

            internal bool IsCancellationRequested =>
                Volatile.Read(ref isCancellationRequested) != 0;

            public void Dispose() => registration.Dispose();
        }

        private static void ValidateLoopCount(int loopCount)
        {
            if (loopCount < 1)
                throw new ArgumentOutOfRangeException(nameof(loopCount));
        }
    }
}
