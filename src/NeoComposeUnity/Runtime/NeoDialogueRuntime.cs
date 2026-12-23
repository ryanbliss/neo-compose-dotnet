// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public interface INeoDialogueLogger
    {
        void LogWarning(string message);
        void LogError(string message);
        void LogException(Exception exception);
    }

    public sealed class UnityNeoDialogueLogger : INeoDialogueLogger
    {
        public void LogWarning(string message) => Debug.LogWarning(message);
        public void LogError(string message) => Debug.LogError(message);
        public void LogException(Exception exception) => Debug.LogException(exception);
    }

    public sealed class NeoDialogueRuntimeOptions
    {
        private static readonly System.Random DefaultRandom = new();
        private DateTime lastClock;
        private string? lastTimestamp;

        public Func<DateTime>? UtcNow
        {
            get; set;
        }
        public Func<double>? RandomDouble
        {
            get; set;
        }
        public TimeSpan? RecencyHalfLife
        {
            get; set;
        }
        public INeoDialogueLogger? Logger
        {
            get; set;
        }
        public INeoDialoguePauseScheduler? PauseScheduler
        {
            get; set;
        }
        public int OnEligibleDebounceMilliseconds { get; set; } = 50;
        public bool OnEligibleEmitAll
        {
            get; set;
        }

        internal INeoDialogueLogger ResolveLogger()
        {
            return Logger ?? new UnityNeoDialogueLogger();
        }

        internal DateTime ResolveUtcNow()
        {
            return UtcNow?.Invoke().ToUniversalTime() ?? DateTime.UtcNow;
        }

        // A game clock can stay at the same tick for many visits. Always
        // ask it for the time, sharing just the immutable ISO representation.
        internal string VisitTimestamp()
        {
            DateTime now = ResolveUtcNow();
            if (now == lastClock && lastTimestamp != null)
                return lastTimestamp;
            lastClock = now;
            return lastTimestamp = now.ToString("o");
        }

        internal double ResolveRandomDouble()
        {
            var value = RandomDouble?.Invoke() ?? DefaultNextDouble();
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 0;
            if (value < 0)
                return 0;
            if (value >= 1)
                return 0.999999999999;
            return value;
        }

        internal TimeSpan ResolveRecencyHalfLife()
        {
            return RecencyHalfLife ?? TimeSpan.FromDays(1);
        }

        internal INeoDialoguePauseScheduler ResolvePauseScheduler()
        {
            return PauseScheduler ?? UnityNeoDialoguePauseScheduler.Instance;
        }

        private static double DefaultNextDouble()
        {
            lock (DefaultRandom)
            {
                return DefaultRandom.NextDouble();
            }
        }
    }

    public interface INeoDialoguePauseScheduler
    {
        IDisposable Schedule(TimeSpan delay, Action callback);
    }

    internal sealed class UnityNeoDialoguePauseScheduler : INeoDialoguePauseScheduler
    {
        public static readonly UnityNeoDialoguePauseScheduler Instance = new();

        private UnityNeoDialoguePauseScheduler()
        {
        }

        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            var cancellation = new CancellationTokenSource();
            RunAsync(delay, callback, cancellation.Token);
            return new NeoDisposableAction(cancellation.Cancel);
        }

        private static async void RunAsync(
            TimeSpan delay,
            Action callback,
            CancellationToken cancellationToken)
        {
            try
            {
                await Awaitable.WaitForSecondsAsync(
                    (float)delay.TotalSeconds,
                    cancellationToken);
                await Awaitable.MainThreadAsync();
                if (!cancellationToken.IsCancellationRequested)
                {
                    callback();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public sealed class NeoOnEligibleOptions
    {
        public int? DebounceMilliseconds
        {
            get; set;
        }
        public bool EmitAll
        {
            get; set;
        }
    }

    public sealed class NeoDialogueWatcher : IDisposable
    {
        private Action? dispose;

        internal NeoDialogueWatcher(Action dispose)
        {
            this.dispose = dispose;
        }

        public void Dispose()
        {
            var current = dispose;
            dispose = null;
            current?.Invoke();
        }
    }

    public enum NeoDialogueState
    {
        Created,
        Started,
        Paused,
        Finished,
        Disposed,
    }

    public sealed class NeoDialogueEligibilityError
    {
        public Exception Exception
        {
            get;
        }
        public string? DialogueId
        {
            get;
        }
        public string? GroupId
        {
            get;
        }

        public NeoDialogueEligibilityError(
            Exception exception,
            string? dialogueId = null,
            string? groupId = null)
        {
            Exception = exception;
            DialogueId = dialogueId;
            GroupId = groupId;
        }
    }

    public delegate object? NeoDialogueValueResolver(string valueId);

    public sealed class NeoDialogueContext
    {
        private object? triggerValue;
        private Dictionary<(string? nodeId, string? optionId), Dictionary<string, object?>>? scriptValues;

        internal object? CurrentPrimary
        {
            get; set;
        }

        /// <summary>
        /// This context as NeoScript reads it at the current node and option.
        /// Every read there shares one value, and a paused body keeps the one
        /// it started with when the dialogue moves on.
        /// </summary>
        internal object ScriptValue
        {
            get
            {
                // Trigger evaluations never move to a body node.
                if (NodeId == null && OptionId == null)
                    return triggerValue ??= Snapshot();
                scriptValues ??= new();
                var position = (NodeId, OptionId);
                if (!scriptValues.TryGetValue(position, out var value))
                    scriptValues[position] = value = Snapshot();
                return value;
            }
        }

        private Dictionary<string, object?> Snapshot() => new(7)
        {
            ["dialogueId"] = DialogueId,
            ["groupId"] = GroupId,
            ["nodeId"] = NodeId,
            ["optionId"] = OptionId,
            ["primary"] = Primary,
            ["trigger"] = Trigger,
            ["linkedValues"] = LinkedValues,
        };

        internal static readonly IReadOnlyDictionary<string, object?> EmptyLinks =
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>());

        internal static NeoDialogueContext UnlinkedTrigger(string id, string? groupId)
        {
            var context = new NeoDialogueContext(id, groupId, null, null, EmptyLinks);
            context.triggerValue = new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(context.Snapshot());
            return context;
        }

        internal static IReadOnlyDictionary<string, object?> ResolveLinks(
            DialogueLinkedValue[]? links, NeoDialogueValueResolver? resolver)
        {
            if (links is not { Length: > 0 })
                return EmptyLinks;
            if (links.Length == 1 && !string.IsNullOrEmpty(links[0].valueId)
                && resolver?.Target is NeoProjectClient project)
            {
                var id = links[0].valueId;
                var resolved = resolver(id);
                return project.SingleLink(id, resolved) ?? new Dictionary<string, object?>(1) { [id] = resolved };
            }
            var values = new Dictionary<string, object?>(links.Length);
            foreach (var link in links)
            {
                if (!string.IsNullOrEmpty(link.valueId))
                    values[link.valueId] = resolver?.Invoke(link.valueId);
            }
            return values;
        }

        public string DialogueId
        {
            get;
        }
        public string? GroupId
        {
            get;
        }
        public string? NodeId
        {
            get; internal set;
        }
        public string? OptionId
        {
            get; internal set;
        }
        public object? Trigger
        {
            get;
        }
        public object? Primary
        {
            get;
        }
        public IReadOnlyDictionary<string, object?> LinkedValues
        {
            get;
        }

        public NeoDialogueContext(
            string dialogueId,
            string? groupId,
            object? trigger,
            object? primary,
            IReadOnlyDictionary<string, object?> linkedValues)
        {
            DialogueId = dialogueId;
            GroupId = groupId;
            Trigger = trigger;
            Primary = primary;
            CurrentPrimary = primary;
            LinkedValues = linkedValues;
        }
    }

    internal sealed class NeoDisposableAction : IDisposable
    {
        private Action? dispose;

        public NeoDisposableAction(Action dispose)
        {
            this.dispose = dispose;
        }

        public void Dispose()
        {
            var current = dispose;
            dispose = null;
            current?.Invoke();
        }
    }
}
