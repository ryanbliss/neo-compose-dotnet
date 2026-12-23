// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using DialogueModel = NeoCompose.Runtime.Json.Dialogue;
using DialogueGroupModel = NeoCompose.Runtime.Json.DialogueGroup;
using PriorityGroupModel = NeoCompose.Runtime.Json.PriorityGroup;

namespace NeoCompose.Runtime
{
    public abstract class NeoDialoguesBase
    {
        private readonly List<Action<NeoDialogue>> eligibleHandlers = new();
        private readonly Dictionary<(string groupId, string? lookupValueId), TriggerGroup>
            dialoguesByTrigger = new();
        private readonly Dictionary<string, DialogueGroupModel[]> groupChains = new(StringComparer.Ordinal);
        private readonly Dictionary<DialogueModel, NeoDialogueContext> unlinkedContexts = new();
        private object indexedSchema;
        private List<DialogueModel>? spareCandidates;
        private readonly Dictionary<DialogueModel, (string text, DateTime utc)> lastVisits = new();
        private readonly Queue<NeoDialogueRequest> requests = new();
        // The running dialogue's id and every queued one, so none queues twice.
        private readonly HashSet<string> requestedIds = new(StringComparer.Ordinal);
        private NeoDialogueRequest? running;
        private NeoDialogueRequest? ended;
        private bool runningTurn;
        private bool warnedNoPresenter;

        protected NeoClient client
        {
            get;
        }
        protected NeoDialogueRuntimeOptions options
        {
            get;
        }
        protected INeoDialogueLogger logger
        {
            get;
        }
        protected INeoDialogueMemoryStore? memoryStore
        {
            get;
        }
        protected NeoDialogueValueResolver? valueResolver
        {
            get;
        }

        public event Action<NeoDialogueEligibilityError>? OnEligibleError;

        /// <summary>
        /// Raised when a triggered dialogue takes its turn. Subscribe to its
        /// <see cref="NeoDialogue.OnShow"/>, <see cref="NeoDialogue.OnPause"/>,
        /// and <see cref="NeoDialogue.OnError"/> here. The SDK calls
        /// <c>Start()</c> right after every handler returns.
        /// </summary>
        public event Action<NeoDialogue>? OnTrigger;

        /// <summary>Dialogues over <paramref name="project"/>, whose values resolve to its generated views.</summary>
        protected NeoDialoguesBase(
            NeoProjectClient project,
            NeoDialogueRuntimeOptions? options,
            INeoDialogueMemoryStore? memoryStore)
            : this(project.Client, options, memoryStore, project.ResolveValue)
        {
        }

        protected NeoDialoguesBase(
            NeoClient client,
            NeoDialogueRuntimeOptions? options = null,
            INeoDialogueMemoryStore? memoryStore = null,
            NeoDialogueValueResolver? valueResolver = null)
        {
            this.client = client;
            this.options = options ?? new NeoDialogueRuntimeOptions();
            logger = this.options.ResolveLogger();
            this.memoryStore = memoryStore;
            this.valueResolver = valueResolver;
            indexedSchema = client.SchemaResolution;
            IndexTriggers();
            // Self-register so runtime values (e.g. NeoDialogueReference) can
            // reach the trigger API through the client without a compile-time
            // dependency on the generated NeoDialogues.
            client.RegisterDialoguesApi(this);
        }

        private sealed class TriggerGroup
        {
            internal readonly List<KeyValuePair<string, DialogueModel>> entries = new();
            internal bool hasDynamicTriggers;
            internal DialogueModel[]? finalists;
        }

        private void IndexTriggers()
        {
            foreach (var entry in client.dialogues)
            {
                var dialogue = entry.Value;
                var settings = dialogue.triggerNode?.dialogueGroupSettings;
                if (string.IsNullOrEmpty(settings?.dialogueGroupId))
                    continue;
                var key = (settings.dialogueGroupId, settings.lookupValueId);
                if (!dialoguesByTrigger.TryGetValue(key, out var group))
                    dialoguesByTrigger.Add(key, group = new());
                group.entries.Add(entry);
                if (dialogue.triggerNode!.conditions is { Length: > 0 }
                    || dialogue.triggerNode.occurrenceLimitSettings != null)
                    group.hasDynamicTriggers = true;
            }
        }

        /// <summary>
        /// Triggers a direct dialogue. Returns true when it started or was
        /// queued; <paramref name="onFinish"/> runs once it ends.
        /// </summary>
        public bool TryTrigger(string dialogueId, Action? onFinish = null)
        {
            client.EnsureNotDisposed();
            if (!HasPresenter())
                return false;
            if (!TryEvaluateDirectDialogue(dialogueId, out var data, out var trigger, out var error))
            {
                if (data == null)
                    logger.LogWarning($"Dialogue '{dialogueId}' was not found.");
                else if (error != null)
                    logger.LogException(error);
                return false;
            }
            return Enqueue(data!, trigger, onFinish);
        }

        public int VisitCount(string pointer)
        {
            return NeoDialogueMemoryQueries.VisitCount(memoryStore, pointer);
        }

        public bool HasVisited(string pointer)
        {
            return NeoDialogueMemoryQueries.HasVisited(memoryStore, pointer);
        }

        /// <summary>
        /// Evaluates whether a direct dialogue can trigger without constructing or
        /// registering a runtime <see cref="NeoDialogue"/> instance.
        /// </summary>
        public bool CanTrigger(string dialogueId)
        {
            client.EnsureNotDisposed();
            return TryEvaluateDirectDialogue(dialogueId, out _, out _, out _);
        }

        private bool TryEvaluateDirectDialogue(
            string dialogueId,
            out DialogueModel? data,
            out object? trigger,
            out Exception? error)
        {
            error = null;
            trigger = null;
            if (!client.dialogues.TryGetValue(dialogueId, out data))
                return false;

            var validationError = ValidateBody(data) ?? ValidateDirectLookup(data, out trigger);
            if (validationError != null)
            {
                error = validationError;
                return false;
            }

            var groupId = data.triggerNode?.dialogueGroupSettings?.dialogueGroupId;
            var chain = GetGroupChain(groupId);
            NeoDialogueContext? context = null;
            try
            {
                if (!EvaluateGroupConditions(chain, groupId, trigger, data, ref context))
                    return false;
                return PassesOccurrenceLimit(data) && PassesConditions(data, trigger, context);
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
        }

        internal bool CanTriggerGroup(
            string groupId,
            object? trigger,
            string? lookupValueId)
        {
            client.EnsureNotDisposed();
            return TrySelectGroupDialogue(groupId, trigger, lookupValueId, rank: false, out _, out _);
        }

        internal bool TryTriggerGroup(string groupId, Action? onFinish)
        {
            client.EnsureNotDisposed();
            return HasPresenter() && TrySelectAndEnqueue(groupId, null, null, onFinish);
        }

        internal bool TryTriggerLookupGroup(
            string groupId,
            object? lookup,
            string? lookupValueId,
            Action? onFinish)
        {
            client.EnsureNotDisposed();
            if (!HasPresenter())
                return false;
            if (string.IsNullOrEmpty(lookupValueId))
            {
                logger.LogException(new InvalidOperationException(
                    $"Lookup dialogue group '{groupId}' requires a value with a Neo value id."));
                return false;
            }
            return TrySelectAndEnqueue(groupId, lookup, lookupValueId, onFinish);
        }

        private bool TrySelectAndEnqueue(
            string groupId,
            object? trigger,
            string? lookupValueId,
            Action? onFinish)
        {
            bool selected = TrySelectGroupDialogue(groupId, trigger, lookupValueId, rank: true,
                out var data, out var warnings);
            if (warnings != null)
            {
                foreach (string warning in warnings)
                    logger.LogWarning(warning);
            }
            return selected && Enqueue(data!, trigger, onFinish);
        }

        /// <summary>
        /// One warning per client: a host without a presenter rejects every
        /// request rather than queueing dialogues nothing will show.
        /// </summary>
        private bool HasPresenter()
        {
            if (OnTrigger != null)
                return true;
            if (!warnedNoPresenter)
            {
                warnedNoPresenter = true;
                logger.LogWarning(
                    "Dialogue request rejected because nothing presents dialogues. Subscribe to Dialogues.OnTrigger before triggering.");
            }
            return false;
        }

        private bool Enqueue(DialogueModel data, object? trigger, Action? onFinish)
        {
            if (!requestedIds.Add(data.id))
                return false;
            requests.Enqueue(new NeoDialogueRequest(data, trigger, onFinish));
            client.RunDialogueTurn();
            return true;
        }

        /// <summary>
        /// Ends a finished dialogue's turn and starts queued ones until one
        /// is running. The client calls it only outside NeoScript executions;
        /// a request or end inside one reaches here at the outermost exit.
        /// </summary>
        internal void RunTurn()
        {
            // Code a turn runs can end or request a dialogue; this loop
            // picks that up instead of nesting a second turn.
            if (runningTurn)
                return;
            runningTurn = true;
            try
            {
                while (true)
                {
                    if (ended != null)
                    {
                        Action? onFinish = ended.onFinish;
                        ended = null;
                        RunOnFinish(onFinish);
                        continue;
                    }
                    if (running != null || requests.Count == 0)
                        return;
                    Start(requests.Dequeue());
                }
            }
            finally
            {
                runningTurn = false;
            }
        }

        private void Start(NeoDialogueRequest request)
        {
            Action<NeoDialogue>? presenter = OnTrigger;
            if (presenter == null)
            {
                logger.LogWarning(
                    $"Dropped {requests.Count + 1} queued dialogue requests because Dialogues.OnTrigger has no subscriber.");
                ClearRequests();
                return;
            }
            running = request;
            NeoDialogue? dialogue = null;
            try
            {
                dialogue = CreateDialogue(request, () => End(request));
                presenter(dialogue);
            }
            catch (Exception error)
            {
                logger.LogException(error);
                if (dialogue == null)
                    End(request);
                else
                    dialogue.Dispose();
                return;
            }
            // A presenter that disposed the dialogue already ended its turn.
            if (dialogue.State != NeoDialogueState.Created)
                return;
            try
            {
                dialogue.Start();
            }
            catch (Exception error)
            {
                // A failure Start() rethrows was logged when it disposed the dialogue.
                if (dialogue.State != NeoDialogueState.Disposed)
                    logger.LogException(error);
                dialogue.Dispose();
            }
        }

        private void End(NeoDialogueRequest request)
        {
            requestedIds.Remove(request.data.id);
            running = null;
            ended = request;
            client.RunDialogueTurn();
        }

        private void RunOnFinish(Action? onFinish)
        {
            try
            {
                onFinish?.Invoke();
            }
            catch (Exception error)
            {
                logger.LogException(error);
            }
        }

        /// <summary>Client disposal: nothing queued runs, and no <c>onFinish</c> does either.</summary>
        internal void ClearRequests()
        {
            requests.Clear();
            requestedIds.Clear();
            running = null;
            ended = null;
        }

        private bool TrySelectGroupDialogue(
            string groupId,
            object? trigger,
            string? lookupValueId,
            bool rank,
            out DialogueModel? selected,
            out List<string>? warnings)
        {
            selected = null;
            warnings = null;
            var chain = GetGroupChain(groupId);
            if (chain.Length == 0)
            {
                if (rank)
                    logger.LogWarning($"Dialogue group '{groupId}' was not found.");
                return false;
            }
            NeoDialogueContext? context = null;
            try
            {
                if (!EvaluateGroupConditions(chain, groupId, trigger, null, ref context))
                    return false;
            }
            catch (Exception ex)
            {
                if (rank)
                    logger.LogException(ex);
                return false;
            }

            if (!dialoguesByTrigger.TryGetValue((groupId, lookupValueId), out var indexed))
            {
                if (rank)
                    logger.LogWarning(lookupValueId is null
                        ? $"Dialogue group '{groupId}' has no standard trigger dialogues."
                        : $"Dialogue group '{groupId}' has no trigger dialogues linked to value '{lookupValueId}'.");
                return false;
            }

            // A group with no per-dialogue conditions or limits has a fixed
            // priority band. Group conditions above and visit ties below stay live.
            if (indexed.finalists is { } finalists)
            {
                if (!rank || finalists.Length == 1)
                {
                    selected = finalists[0];
                    return true;
                }
            }

            // CanTrigger is existential. Only a request needs the full set,
            // including warnings for candidates which lose the ranking.
            var candidates = rank ? spareCandidates ?? new List<DialogueModel>(indexed.entries.Count) : null;
            if (rank)
                spareCandidates = null;
            try
            {
                if (indexed.finalists != null)
                {
                    candidates!.AddRange(indexed.finalists);
                    selected = BreakVisitAndRecencyTie(candidates);
                    return true;
                }
                bool checkIds = false;
                for (int i = 0; i < indexed.entries.Count; i++)
                {
                    var entry = indexed.entries[i];
                    var dialogue = entry.Value;
                    var invalid = ValidateBody(dialogue);
                    if (invalid != null)
                    {
                        if (rank)
                            (warnings ??= new()).Add(invalid.Message);
                        continue;
                    }
                    if (!PassesOccurrenceLimit(dialogue))
                        continue;
                    if (dialogue.triggerNode!.conditions is { Length: > 0 }
                        && !PassesCandidateConditions(dialogue, trigger, rank, ref warnings))
                        continue;
                    if (!rank)
                        return true;
                    // The export map already guarantees unique keys.
                    checkIds |= entry.Key != dialogue.id;
                    candidates!.Add(dialogue);
                }
                if (candidates is not { Count: > 0 })
                    return false;
                if (checkIds)
                    ValidateDistinctIds(candidates);
                FilterByPriority(candidates, chain, groupId, ref warnings);
                if (!indexed.hasDynamicTriggers && warnings == null)
                    indexed.finalists = candidates.ToArray();
                selected = candidates.Count == 1 ? candidates[0] : BreakVisitAndRecencyTie(candidates);
                return true;
            }
            finally
            {
                // Resolvers and script callbacks can make nested requests.
                if (candidates != null)
                {
                    candidates.Clear();
                    spareCandidates = candidates;
                }
            }
        }

        private bool PassesCandidateConditions(DialogueModel dialogue, object? trigger, bool rank, ref List<string>? warnings)
        {
            try
            {
                // A standard trigger with no linked values has only export
                // ids in its context. Reuse that read-only input, never its result.
                if (trigger == null && string.IsNullOrEmpty(dialogue.primaryLinkedValueId)
                    && string.IsNullOrEmpty(dialogue.triggerNode!.primaryLinkedValueId)
                    && dialogue.linkedValues is not { Length: > 0 })
                {
                    if (!unlinkedContexts.TryGetValue(dialogue, out var context))
                    {
                        context = NeoDialogueContext.UnlinkedTrigger(dialogue.id,
                            dialogue.triggerNode.dialogueGroupSettings?.dialogueGroupId);
                        unlinkedContexts.Add(dialogue, context);
                    }
                    return NeoDialogueConditionEvaluator.EvaluateAll(client, dialogue.triggerNode.conditions, context, memoryStore);
                }
                return PassesConditions(dialogue, trigger, null);
            }
            catch (Exception ex)
            {
                if (rank)
                    (warnings ??= new()).Add(NeoScript.NeoScriptDebug.FormatError(ex));
                return false;
            }
        }

        private bool PassesConditions(DialogueModel dialogue, object? trigger, NeoDialogueContext? context)
        {
            if (dialogue.triggerNode?.conditions is not { Length: > 0 } conditions)
                return true;
            context ??= CreateContext(dialogue, trigger);
            context.CurrentPrimary = ResolvePrimary(dialogue.triggerNode.primaryLinkedValueId)
                ?? context.Primary ?? trigger;
            return NeoDialogueConditionEvaluator.EvaluateAll(client, conditions, context, memoryStore);
        }

        public NeoDialogueWatcher OnEligible(Action<NeoDialogue> handler)
        {
            return OnEligible(handler, new NeoOnEligibleOptions());
        }

        public NeoDialogueWatcher OnEligible(Action<NeoDialogue> handler, NeoOnEligibleOptions options)
        {
            eligibleHandlers.Add(handler);
            return new NeoDialogueWatcher(() => eligibleHandlers.Remove(handler));
        }

        protected void EmitEligible(NeoDialogue dialogue)
        {
            foreach (var handler in eligibleHandlers.ToArray())
            {
                handler(dialogue);
            }
        }

        protected void EmitEligibleError(NeoDialogueEligibilityError error)
        {
            if (OnEligibleError != null)
            {
                OnEligibleError.Invoke(error);
                return;
            }
            logger.LogException(error.Exception);
        }

        /// <summary>
        /// Builds a request's dialogue when its turn comes, so a queued one
        /// registers nothing and records no visit while it waits.
        /// </summary>
        private NeoDialogue CreateDialogue(NeoDialogueRequest request, Action ended)
        {
            DialogueModel data = request.data;
            return new NeoDialogue(
                client,
                data,
                CreateContext(data, request.trigger),
                logger,
                options,
                memoryStore,
                valueResolver,
                data.triggerNode?.dialogueGroupSettings?.dialogueGroupId,
                ended);
        }

        protected NeoDialogueContext CreateContext(
            DialogueModel data,
            object? trigger = null)
        {
            string? groupId = data.triggerNode?.dialogueGroupSettings?.dialogueGroupId;
            return new NeoDialogueContext(
                data.id,
                groupId,
                trigger,
                ResolvePrimary(data.primaryLinkedValueId),
                NeoDialogueContext.ResolveLinks(data.linkedValues, valueResolver));
        }

        protected internal object? ResolveValue(string valueId)
        {
            return valueResolver?.Invoke(valueId);
        }

        internal static string? GetValueId(object? value)
        {
            return value is INeoValueReference reference
                ? reference.valueId
                : null;
        }

        private static Exception? ValidateBody(DialogueModel dialogue)
        {
            if (dialogue.triggerNode == null)
            {
                return new InvalidOperationException(
                    $"Dialogue '{dialogue.id}' is missing a trigger node.");
            }
            if (string.IsNullOrEmpty(dialogue.triggerNode.toNodeId))
            {
                return new InvalidOperationException(
                    $"Dialogue '{dialogue.id}' trigger node does not point to a body node.");
            }
            if (dialogue.nodes == null || !dialogue.nodes.ContainsKey(dialogue.triggerNode.toNodeId!))
            {
                return new InvalidOperationException(
                    $"Dialogue '{dialogue.id}' trigger node points to missing body node '{dialogue.triggerNode.toNodeId}'.");
            }

            return null;
        }

        private Exception? ValidateDirectLookup(DialogueModel dialogue, out object? trigger)
        {
            trigger = null;
            var settings = dialogue.triggerNode!.dialogueGroupSettings;
            var groupId = settings?.dialogueGroupId;
            if (groupId != null
                && client.dialogueGroups.TryGetValue(groupId, out var group)
                && group is NeoCompose.Runtime.Json.LookupDialogueGroup)
            {
                string? lookupValueId = settings?.lookupValueId;
                if (string.IsNullOrEmpty(lookupValueId))
                {
                    return new InvalidOperationException(
                        $"Lookup dialogue '{dialogue.id}' is missing lookupValueId.");
                }
                if (!client.TryGetValue(lookupValueId!, out NeoCompose.Runtime.Json.MemberValue? _))
                {
                    return new InvalidOperationException(
                        $"Lookup dialogue '{dialogue.id}' references missing lookup value '{lookupValueId}'.");
                }
                trigger = ResolveValue(lookupValueId!);
                if (trigger == null)
                {
                    return new InvalidOperationException(
                        $"Lookup dialogue '{dialogue.id}' could not resolve lookup value '{lookupValueId}'.");
                }
            }
            return null;
        }

        private object? ResolvePrimary(string? primaryLinkedValueId)
        {
            if (string.IsNullOrEmpty(primaryLinkedValueId))
                return null;
            return ResolveValue(primaryLinkedValueId!);
        }

        private bool EvaluateGroupConditions(
            DialogueGroupModel[] chain,
            string? groupId,
            object? trigger,
            DialogueModel? data,
            ref NeoDialogueContext? context)
        {
            foreach (var group in chain)
            {
                if (group.conditions is not { Length: > 0 })
                    continue;
                context ??= data != null ? CreateContext(data, trigger)
                    : new NeoDialogueContext("", groupId, trigger, null, NeoDialogueContext.EmptyLinks);
                context.CurrentPrimary = trigger;
                if (!NeoDialogueConditionEvaluator.EvaluateAll(client, group.conditions, context, memoryStore))
                    return false;
            }
            return true;
        }

        // Like trigger membership, the parent path belongs to the export.
        // Keep its order, never the result of a condition or memory read.
        private DialogueGroupModel[] GetGroupChain(string? groupId)
        {
            if (string.IsNullOrEmpty(groupId))
                return Array.Empty<DialogueGroupModel>();
            if (!ReferenceEquals(indexedSchema, client.SchemaResolution))
            {
                groupChains.Clear();
                dialoguesByTrigger.Clear();
                lastVisits.Clear();
                unlinkedContexts.Clear();
                IndexTriggers();
                indexedSchema = client.SchemaResolution;
            }
            if (groupChains.TryGetValue(groupId!, out var cached))
                return cached;
            var chain = new List<DialogueGroupModel>();
            var seen = new HashSet<string>();
            string? currentId = groupId;
            while (!string.IsNullOrEmpty(currentId)
                && seen.Add(currentId)
                && client.dialogueGroups.TryGetValue(currentId, out var group))
            {
                chain.Add(group);
                currentId = group.parentDialogueGroupId;
            }
            if (chain.Count == 0)
                return Array.Empty<DialogueGroupModel>();
            chain.Reverse();
            return groupChains[groupId!] = chain.ToArray();
        }

        private bool PassesOccurrenceLimit(DialogueModel dialogue)
        {
            var limit = dialogue.triggerNode?.occurrenceLimitSettings;
            if (limit == null)
                return true;
            var visitCount = memoryStore
                ?.FindDialogueMemory(dialogue.id)
                ?.VisitCount
                ?? 0;
            return visitCount < limit.count;
        }

        private static void ValidateDistinctIds(List<DialogueModel> candidates)
        {
            var ids = new HashSet<string>(candidates.Count, StringComparer.Ordinal);
            foreach (var dialogue in candidates)
            {
                if (dialogue.id is null)
                    throw new ArgumentNullException(nameof(dialogue.id));
                if (!ids.Add(dialogue.id))
                    throw new ArgumentException($"Duplicate dialogue id '{dialogue.id}'.");
            }
        }

        private void FilterByPriority(
            List<DialogueModel> candidates,
            DialogueGroupModel[] chain,
            string groupId,
            ref List<string>? warnings)
        {
            var priorityGroup = ResolvePriorityGroup(chain, groupId, ref warnings);
            // Filter the private candidate list in place, keeping ties in trigger order.
            int bestCount = 0;
            int topPriority = int.MaxValue;
            // Any explicit int, even int.MaxValue, precedes an omitted order.
            long bestOrder = long.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                var dialogue = candidates[i];
                int priority = PriorityIndex(dialogue, priorityGroup, ref warnings);
                long order = dialogue.triggerNode?.dialogueGroupSettings?.priority?.relativeOrder ?? long.MaxValue;
                if (priority > topPriority)
                    continue;
                if (priority == topPriority && order > bestOrder)
                    continue;
                if (priority != topPriority || order != bestOrder)
                {
                    topPriority = priority;
                    bestOrder = order;
                    bestCount = 0;
                }
                candidates[bestCount++] = dialogue;
            }
            candidates.RemoveRange(bestCount, candidates.Count - bestCount);
            if (bestCount > 1 && bestOrder != long.MaxValue)
                (warnings ??= new()).Add($"Multiple dialogues share relativeOrder {bestOrder} in group '{groupId}'.");
        }

        private PriorityGroupModel? ResolvePriorityGroup(
            DialogueGroupModel[] chain,
            string groupId,
            ref List<string>? warnings)
        {
            string? priorityGroupId = null;
            foreach (var group in chain)
            {
                if (string.IsNullOrEmpty(group.priorityGroupIdOverride))
                    continue;
                priorityGroupId = group.priorityGroupIdOverride;
            }
            priorityGroupId ??= client.project.defaultPriorityGroupId;

            if (string.IsNullOrEmpty(priorityGroupId))
                return null;
            if (client.priorityGroups.TryGetValue(priorityGroupId!, out var priorityGroup))
            {
                return priorityGroup;
            }

            (warnings ??= new()).Add($"Dialogue group '{groupId}' references missing priority group '{priorityGroupId}'.");

            string? fallbackId = client.project.defaultPriorityGroupId;
            if (!string.IsNullOrEmpty(fallbackId)
                && fallbackId != priorityGroupId
                && client.priorityGroups.TryGetValue(fallbackId!, out var fallback))
            {
                return fallback;
            }
            return null;
        }

        private int PriorityIndex(
            DialogueModel dialogue,
            PriorityGroupModel? priorityGroup,
            ref List<string>? warnings)
        {
            if (priorityGroup?.options == null || priorityGroup.options.Length == 0)
                return 0;
            string? priorityOptionId = dialogue
                .triggerNode
                ?.dialogueGroupSettings
                ?.priority
                ?.priorityOptionId;
            int lowest = priorityGroup.options.Length - 1;
            if (string.IsNullOrEmpty(priorityOptionId))
                return lowest;
            for (int i = 0; i < priorityGroup.options.Length; i++)
            {
                if (priorityGroup.options[i].id == priorityOptionId)
                    return i;
            }
            (warnings ??= new()).Add($"Dialogue '{dialogue.id}' references missing priority option '{priorityOptionId}'.");
            return lowest;
        }

        private DialogueModel BreakVisitAndRecencyTie(List<DialogueModel> candidates)
        {
            int lowest = int.MaxValue;
            int count = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                var dialogue = candidates[i];
                int visits = VisitCount(dialogue);
                if (visits > lowest)
                    continue;
                if (visits < lowest)
                {
                    lowest = visits;
                    count = 0;
                }
                candidates[count++] = dialogue;
            }
            if (count == 1)
                return candidates[0];
            candidates.RemoveRange(count, candidates.Count - count);
            return WeightedRandomByLastVisitedAt(candidates);
        }

        private int VisitCount(DialogueModel dialogue)
        {
            return memoryStore?.FindDialogueMemory(dialogue.id)?.VisitCount ?? 0;
        }

        private DialogueModel WeightedRandomByLastVisitedAt(List<DialogueModel> candidates)
        {
            var now = options.ResolveUtcNow();
            double total = 0;
            double halfLife = Math.Max(1, options.ResolveRecencyHalfLife().TotalSeconds);
            Span<double> weights = candidates.Count <= 256
                ? stackalloc double[candidates.Count]
                : new double[candidates.Count];
            for (int i = 0; i < candidates.Count; i++)
            {
                weights[i] = RecencyWeight(candidates[i], now, halfLife);
                total += weights[i];
            }

            double selected = options.ResolveRandomDouble() * total;
            for (int i = 0; i < candidates.Count; i++)
            {
                selected -= weights[i];
                if (selected <= 0)
                    return candidates[i];
            }
            return candidates[candidates.Count - 1];
        }

        private double RecencyWeight(DialogueModel dialogue, DateTime now, double halfLife)
        {
            string? text = memoryStore?.FindDialogueMemory(dialogue.id)?.LastVisitedAt;
            if (string.IsNullOrEmpty(text))
                return 4;
            if (!lastVisits.TryGetValue(dialogue, out var visit) || visit.text != text)
            {
                if (!DateTime.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed))
                    return 4;
                visit = (text!, parsed);
                // Only retain complete UTC timestamps. Other accepted formats
                // (e.g. a time without a date) can depend on the day of parsing.
                if (text!.Length >= 20 && text[10] == 'T' && text[^1] == 'Z')
                    lastVisits[dialogue] = visit;
            }
            double age = Math.Max(0, (now - visit.utc).TotalSeconds);
            return Math.Min(4, 1 + age / halfLife);
        }
    }

    public abstract class NeoDialogueGroupBase
    {
        protected NeoDialoguesBase root
        {
            get;
        }
        protected string groupId
        {
            get;
        }
        public string GroupId
        {
            get;
        }

        protected NeoDialogueGroupBase(NeoDialoguesBase root, string groupId)
        {
            this.root = root;
            this.groupId = groupId;
            GroupId = groupId;
        }

        public NeoDialogueWatcher OnEligible(Action<NeoDialogue> handler)
        {
            return OnEligible(handler, new NeoOnEligibleOptions());
        }

        public virtual NeoDialogueWatcher OnEligible(
            Action<NeoDialogue> handler,
            NeoOnEligibleOptions options)
        {
            return new NeoDialogueWatcher(() => { });
        }
    }

    public abstract class NeoTriggerableDialogueGroup : NeoDialogueGroupBase
    {
        public event Action<NeoDialogueEligibilityError>? OnEligibleError;

        protected NeoTriggerableDialogueGroup(NeoDialoguesBase root, string groupId)
            : base(root, groupId) { }

        protected void EmitEligibleError(NeoDialogueEligibilityError error)
        {
            OnEligibleError?.Invoke(error);
        }
    }

    public abstract class NeoStandardDialogueGroup : NeoTriggerableDialogueGroup
    {
        protected NeoStandardDialogueGroup(NeoDialoguesBase root, string groupId)
            : base(root, groupId) { }

        protected bool TryTriggerStandard(Action? onFinish)
        {
            return root.TryTriggerGroup(groupId, onFinish);
        }

        /// <summary>
        /// Evaluates group eligibility without constructing a dialogue instance.
        /// </summary>
        public bool CanTrigger()
        {
            return root.CanTriggerGroup(groupId, null, null);
        }
    }

    public abstract class NeoLookupDialogueGroup<TLookup> : NeoTriggerableDialogueGroup
        where TLookup : class
    {
        protected NeoLookupDialogueGroup(NeoDialoguesBase root, string groupId)
            : base(root, groupId) { }

        protected bool TryTriggerLookup(TLookup lookup, Action? onFinish)
        {
            if (lookup == null)
                throw new ArgumentNullException(nameof(lookup));
            return root.TryTriggerLookupGroup(
                groupId,
                lookup,
                NeoDialoguesBase.GetValueId(lookup),
                onFinish);
        }

        /// <summary>
        /// Evaluates lookup-group eligibility without constructing a dialogue instance.
        /// </summary>
        public bool CanTrigger(TLookup lookup)
        {
            if (lookup == null)
                throw new ArgumentNullException(nameof(lookup));
            string? valueId = NeoDialoguesBase.GetValueId(lookup);
            if (string.IsNullOrEmpty(valueId))
                return false;
            return root.CanTriggerGroup(groupId, lookup, valueId);
        }
    }

    /// <summary>A selected dialogue waiting for its turn, or the one running.</summary>
    internal sealed class NeoDialogueRequest
    {
        internal readonly DialogueModel data;
        internal readonly object? trigger;
        internal readonly Action? onFinish;

        internal NeoDialogueRequest(DialogueModel data, object? trigger, Action? onFinish)
        {
            this.data = data;
            this.trigger = trigger;
            this.onFinish = onFinish;
        }
    }

    public abstract class NeoFolderDialogueGroup : NeoDialogueGroupBase
    {
        protected NeoFolderDialogueGroup(NeoDialoguesBase root, string groupId)
            : base(root, groupId) { }
    }
}
