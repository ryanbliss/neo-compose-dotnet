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
        private object indexedSchema;
        private TriggerEntry[]? spareCandidates;
        private readonly INeoIndexedDialogueMemoryStore? indexedMemory;
        private readonly Queue<NeoDialogueRequest> requests = new();
        // The running dialogue's id and every queued one, so none queues twice.
        private readonly HashSet<string> requestedIds = new(StringComparer.Ordinal);
        private NeoDialogueRequest? running;
        private NeoDialogueRequest? ended;
        private const int MaxStartsPerTurn = 16;
        private readonly Dictionary<string, int> starts = new(StringComparer.Ordinal);
        private string? turnSource;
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
            // Existing generated projects supply their exact generated memory
            // type. A custom store or override must opt in on its own.
            if (indexedMemory == null && memoryStore is NeoGeneratedClassValue view
                && ReferenceEquals(view.Client, client) && project.ClassIdsByType.ContainsKey(view.GetType()))
                indexedMemory = new GeneratedMemoryIndex(project, view, memoryStore);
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
            indexedMemory = memoryStore as INeoIndexedDialogueMemoryStore;
            this.valueResolver = valueResolver;
            indexedSchema = client.SchemaResolution;
            IndexTriggers();
            // Self-register so runtime values (e.g. NeoDialogueReference) can
            // reach the trigger API through the client without a compile-time
            // dependency on the generated NeoDialogues.
            client.RegisterDialoguesApi(this);
        }

        private sealed class TriggerEntry
        {
            internal readonly string key;
            internal readonly DialogueModel dialogue;
            internal NeoDialogueContext? context;
            internal bool validBody;
            internal NeoDialogueConditionEvaluator.ScalarTest? test;
            internal string? lastVisit;
            internal DateTime lastUtc;
            internal INeoDialogueMemory? memory;
            internal long? memoryRevision;
            internal NeoMemberInt? visits;
            internal NeoMemberString? timestamp;

            internal TriggerEntry(string key, DialogueModel dialogue)
            {
                this.key = key;
                this.dialogue = dialogue;
            }
        }

        private sealed class TriggerGroup
        {
            internal readonly List<TriggerEntry> entries = new();
            internal bool hasDynamicTriggers;
            internal TriggerEntry[]? finalists;
        }

        // A branch exists only for an authored prefix. Rankings and dynamic
        // checks belong to the complete key, never to intermediate records.
        private sealed class RouteBranch
        {
            internal Dictionary<string, RouteBranch>? children;
            internal TriggerGroup? bucket;

            internal RouteBranch Add(string key)
            {
                children ??= new(StringComparer.Ordinal);
                if (!children.TryGetValue(key, out var next))
                    children.Add(key, next = new());
                return next;
            }
        }

        private readonly RouteBranch routes = new();

        private void IndexTriggers()
        {
            foreach (var entry in client.dialogues)
            {
                var dialogue = entry.Value;
                var settings = dialogue.triggerNode?.dialogueGroupSettings;
                if (string.IsNullOrEmpty(settings?.dialogueGroupId))
                    continue;
                TriggerGroup group;
                if (settings.route is { } route)
                {
                    var chain = GetGroupChain(settings.dialogueGroupId);
                    if (RouteError(chain, settings, route) is { } error)
                    {
                        logger.LogWarning($"Dialogue '{dialogue.id}': {error}");
                        continue;
                    }
                    var branch = routes.Add(settings.dialogueGroupId);
                    foreach (var binding in route)
                        branch = branch.Add(binding.valueId);
                    group = branch.bucket ??= new();
                }
                else
                {
                    var key = (settings.dialogueGroupId, settings.lookupValueId);
                    if (!dialoguesByTrigger.TryGetValue(key, out var found))
                        dialoguesByTrigger.Add(key, found = new());
                    group = found;
                }
                group.entries.Add(new TriggerEntry(entry.Key, dialogue));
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

            var validationError = ValidateBody(data);
            if (validationError != null)
            {
                error = validationError;
                return false;
            }

            var groupId = data.triggerNode?.dialogueGroupSettings?.dialogueGroupId;
            var chain = GetGroupChain(groupId);
            if (!string.IsNullOrEmpty(groupId) && chain.Length == 0)
            {
                error = new InvalidOperationException($"Dialogue '{dialogueId}' has an invalid group path '{groupId}'.");
                return false;
            }
            NeoDialogueContext? context = null;
            try
            {
                error = ValidateDirectLookup(data, chain, out trigger, out var records);
                if (error != null || !EvaluateGroupConditions(chain, groupId, trigger, data, ref context, records))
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

        internal bool RequestRoute(string groupId, object?[] records, string?[]? ids, bool rank, Action? onFinish)
        {
            client.EnsureNotDisposed();
            if (rank && !HasPresenter())
                return false;
            var chain = GetGroupChain(groupId);
            if (chain.Length == 0 || !InheritsLookup(chain) || chain[^1] is Json.FolderDialogueGroup)
                return false;
            if (routes.children == null || !routes.children.TryGetValue(groupId, out var next))
                next = null;
            int slot = 0;
            foreach (var group in chain)
            {
                if (group is not Json.LookupDialogueGroup)
                    continue;
                string? id = slot >= records.Length ? null : ids == null ? GetValueId(records[slot]) : ids[slot];
                if (string.IsNullOrEmpty(id) || records[slot] == null || !client.TryGetValue(id!, out Json.MemberValue? _))
                {
                    if (rank)
                        logger.LogWarning($"Dialogue group '{groupId}' requires a valid record for slot {slot + 1} ('{group.id}').");
                    return false;
                }
                if (next?.children == null || !next.children.TryGetValue(id!, out next))
                    next = null;
                slot++;
            }
            if (slot != records.Length)
            {
                if (rank)
                    logger.LogWarning($"Dialogue group '{groupId}' has no slot {slot + 1}.");
                return false;
            }
            if (next?.bucket == null)
                return false;
            var trigger = records[^1];
            bool selected = TrySelectGroupDialogue(groupId, trigger, null, rank, out var data, out var warnings,
                records, next.bucket);
            if (warnings != null)
                foreach (var warning in warnings)
                    logger.LogWarning(warning);
            return selected && (!rank || Enqueue(data!, trigger, onFinish));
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
            // Completed requests release their ID before the next callback. Bound
            // automatic handoffs without limiting distinct dialogues or later clicks.
            if (starts.TryGetValue(data.id, out int count) && count >= MaxStartsPerTurn)
            {
                if (count == MaxStartsPerTurn)
                {
                    starts[data.id] = count + 1;
                    logger.LogWarning($"Dialogue '{turnSource}' cannot start '{data.id}' more than {MaxStartsPerTurn} times in one synchronous turn.");
                }
                return false;
            }
            if (!requestedIds.Add(data.id))
                return false;
            requests.Enqueue(new NeoDialogueRequest(this, data, trigger, onFinish));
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
                        turnSource = ended.data.id;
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
                starts.Clear();
                turnSource = null;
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
            turnSource = request.data.id;
            starts.TryGetValue(turnSource, out int count);
            starts[turnSource] = count + 1;
            running = request;
            NeoDialogue? dialogue = null;
            try
            {
                dialogue = CreateDialogue(request);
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

        internal void End(NeoDialogueRequest request)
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
            out List<string>? warnings,
            object?[]? records = null, TriggerGroup? indexed = null)
        {
            selected = null;
            warnings = null;
            var chain = GetGroupChain(groupId);
            if (chain.Length == 0 || chain[^1] is Json.FolderDialogueGroup || (records == null && InheritsLookup(chain)))
            {
                if (rank)
                    logger.LogWarning($"Dialogue group '{groupId}' was not found.");
                return false;
            }
            NeoDialogueContext? context = null;
            try
            {
                if (!EvaluateGroupConditions(chain, groupId, trigger, null, ref context, records))
                    return false;
            }
            catch (Exception ex)
            {
                if (rank)
                    logger.LogException(ex);
                return false;
            }

            if (indexed == null && !dialoguesByTrigger.TryGetValue((groupId, lookupValueId), out indexed))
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
                selected = !rank || finalists.Length == 1 ? finalists[0].dialogue : BreakVisitAndRecencyTie(finalists);
                return true;
            }

            // CanTrigger is existential. Only a request needs the full set,
            // including warnings for candidates which lose the ranking.
            TriggerEntry[]? candidates = null;
            int count = 0;
            if (rank)
            {
                int size = indexed.entries.Count;
                candidates = spareCandidates != null && spareCandidates.Length >= size ? spareCandidates : new TriggerEntry[size];
                spareCandidates = null;
            }
            try
            {
                bool checkIds = false;
                for (int i = 0; i < indexed.entries.Count; i++)
                {
                    var entry = indexed.entries[i];
                    var dialogue = entry.dialogue;
                    if (!entry.validBody)
                    {
                        if (ValidateBody(dialogue) is { } invalid)
                        {
                            if (rank)
                                (warnings ??= new()).Add(invalid.Message);
                            continue;
                        }
                        entry.validBody = true;
                    }
                    if (!PassesOccurrenceLimit(dialogue))
                        continue;
                    if (dialogue.triggerNode!.conditions is { Length: > 0 }
                        && !PassesCandidateConditions(entry, trigger, rank, ref warnings))
                        continue;
                    if (!rank)
                        return true;
                    // The export map already guarantees unique keys.
                    checkIds |= entry.key != dialogue.id;
                    candidates![count++] = entry;
                }
                if (count == 0)
                    return false;
                var eligible = candidates.AsSpan(0, count);
                if (checkIds)
                    ValidateDistinctIds(eligible);
                var band = eligible.Slice(0, FilterByPriority(eligible, chain, groupId, ref warnings));
                if (!indexed.hasDynamicTriggers && warnings == null)
                    indexed.finalists = band.ToArray();
                selected = band.Length == 1 ? band[0].dialogue : BreakVisitAndRecencyTie(band);
                return true;
            }
            finally
            {
                // Resolvers and script callbacks can make nested requests.
                if (candidates != null)
                {
                    Array.Clear(candidates, 0, count);
                    spareCandidates = candidates;
                }
            }
        }

        private bool PassesCandidateConditions(TriggerEntry entry, object? trigger, bool rank, ref List<string>? warnings)
        {
            try
            {
                var dialogue = entry.dialogue;
                if (trigger == null && string.IsNullOrEmpty(dialogue.primaryLinkedValueId)
                    && string.IsNullOrEmpty(dialogue.triggerNode!.primaryLinkedValueId)
                    && dialogue.linkedValues is not { Length: > 0 })
                {
                    var conditions = dialogue.triggerNode.conditions!;
                    if (entry.test?.Match(client, conditions) is bool result)
                        return result;
                    entry.context ??= NeoDialogueContext.UnlinkedTrigger(dialogue.id,
                        dialogue.triggerNode.dialogueGroupSettings?.dialogueGroupId);
                    bool matches = NeoDialogueConditionEvaluator.EvaluateAll(client, conditions, entry.context, memoryStore);
                    entry.test = NeoDialogueConditionEvaluator.ScalarTest.Bind(conditions, matches, entry.test);
                    return matches;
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
        private NeoDialogue CreateDialogue(NeoDialogueRequest request)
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
                request);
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

        private static bool InheritsLookup(DialogueGroupModel[] chain)
        {
            for (int i = 0; i + 1 < chain.Length; i++)
                if (chain[i] is Json.LookupDialogueGroup)
                    return true;
            return false;
        }

        private static string? RouteError(DialogueGroupModel[] chain, Json.DialogueGroupSettings settings,
            Json.DialogueRouteBinding[] route)
        {
            if (!InheritsLookup(chain) || chain[^1] is Json.FolderDialogueGroup || settings.lookupValueId != null)
                return $"Invalid route encoding for group '{settings.dialogueGroupId}'.";
            int slot = 0;
            foreach (var group in chain)
            {
                if (group is not Json.LookupDialogueGroup)
                    continue;
                if (slot >= route.Length || route[slot]?.groupId != group.id || string.IsNullOrEmpty(route[slot].valueId))
                    return $"Expected lookup group '{group.id}' at slot {slot + 1}.";
                slot++;
            }
            return slot == route.Length ? null : $"Unexpected slot {slot + 1} for '{settings.dialogueGroupId}'.";
        }

        private Exception? ValidateDirectLookup(DialogueModel dialogue, DialogueGroupModel[] chain,
            out object? trigger, out object?[]? records)
        {
            trigger = null;
            records = null;
            var settings = dialogue.triggerNode!.dialogueGroupSettings;
            var groupId = settings?.dialogueGroupId;
            if (settings?.route is { } route)
            {
                if (RouteError(chain, settings, route) is { } error)
                    return new InvalidOperationException(error);
                records = new object?[route.Length];
                for (int i = 0; i < route.Length; i++)
                {
                    var binding = route[i];
                    if (!client.TryGetValue(binding.valueId, out Json.MemberValue? _)
                        || (records[i] = ResolveValue(binding.valueId)) == null)
                        return new InvalidOperationException($"Invalid value '{binding.valueId}' for '{binding.groupId}' at slot {i + 1}.");
                }
                trigger = records[^1];
                return null;
            }
            if (InheritsLookup(chain))
                return new InvalidOperationException($"Missing route for group '{groupId}'.");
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
            ref NeoDialogueContext? context, object?[]? records)
        {
            int slot = -1;
            foreach (var group in chain)
            {
                if (group is Json.LookupDialogueGroup)
                    slot++;
                if (group.conditions is not { Length: > 0 })
                    continue;
                if (records != null)
                {
                    var subject = records[Math.Max(0, slot)];
                    var local = data != null ? CreateContext(data, subject)
                        : new NeoDialogueContext("", groupId, subject, null, NeoDialogueContext.EmptyLinks);
                    local.CurrentPrimary = subject;
                    if (!NeoDialogueConditionEvaluator.EvaluateAll(client, group.conditions, local, memoryStore))
                        return false;
                    continue;
                }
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
                routes.children?.Clear();
                indexedSchema = client.SchemaResolution;
                IndexTriggers();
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
            if (chain.Count == 0 || !string.IsNullOrEmpty(currentId))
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

        private static void ValidateDistinctIds(ReadOnlySpan<TriggerEntry> candidates)
        {
            var ids = new HashSet<string>(candidates.Length, StringComparer.Ordinal);
            foreach (var entry in candidates)
            {
                var dialogue = entry.dialogue;
                if (dialogue.id is null)
                    throw new ArgumentNullException(nameof(dialogue.id));
                if (!ids.Add(dialogue.id))
                    throw new ArgumentException($"Duplicate dialogue id '{dialogue.id}'.");
            }
        }

        private int FilterByPriority(
            Span<TriggerEntry> candidates,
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
            for (int i = 0; i < candidates.Length; i++)
            {
                var dialogue = candidates[i].dialogue;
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
                candidates[bestCount++] = candidates[i];
            }
            if (bestCount > 1 && bestOrder != long.MaxValue)
                (warnings ??= new()).Add($"Multiple dialogues share relativeOrder {bestOrder} in group '{groupId}'.");
            return bestCount;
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

        private DialogueModel BreakVisitAndRecencyTie(ReadOnlySpan<TriggerEntry> candidates)
        {
            int length = candidates.Length;
            // Nested triggers can share the same fixed band. Compact only indexes.
            Span<int> ties = length <= 256 ? stackalloc int[length] : new int[length];
            var store = indexedMemory is GeneratedMemoryIndex generated && !generated.CanReuse ? null : indexedMemory;
            long revision = store?.DialogueMemoryRevision ?? 0;
            int lowest = int.MaxValue;
            int count = 0;
            for (int i = 0; i < length; i++)
            {
                var entry = candidates[i];
                int visits;
                if (store == null)
                {
                    visits = memoryStore?.FindDialogueMemory(entry.dialogue.id)?.VisitCount ?? 0;
                }
                else
                {
                    if (entry.memoryRevision != revision)
                        BindMemory(store, entry, revision);
                    visits = entry.visits is { isDisposed: false, CommittedRow: Json.NumberMemberValue { value: double number } }
                        ? (int)number : entry.memory?.VisitCount ?? 0;
                }
                if (visits > lowest)
                    continue;
                if (visits < lowest)
                {
                    lowest = visits;
                    count = 0;
                }
                ties[count++] = i;
            }
            if (count == 1)
                return candidates[ties[0]].dialogue;
            var now = options.ResolveUtcNow();
            // The host's clock callback can load a different save.
            long currentRevision = store?.DialogueMemoryRevision ?? 0;
            double total = 0;
            double halfLife = Math.Max(1, options.ResolveRecencyHalfLife().TotalSeconds);
            Span<double> weights = count <= 256 ? stackalloc double[count] : new double[count];
            // A game clock can stamp many visits at the same tick.
            // The time and half-life are fixed within this draw.
            string? previous = null;
            bool sameTimestamp = true;
            double weight = 4;
            for (int i = 0; i < count; i++)
            {
                var entry = candidates[ties[i]];
                string? text;
                if (store == null)
                {
                    text = memoryStore?.FindDialogueMemory(entry.dialogue.id)?.LastVisitedAt;
                }
                else
                {
                    if (revision != currentRevision)
                        BindMemory(store, entry, currentRevision);
                    text = entry.timestamp is
                    {
                        isDisposed: false, CommittedRow: Json.StringMemberValue
                        { neoLocalizationMode: Json.NeoStringLocalizationMode.Literal } literal
                    }
                        ? literal.value : entry.memory?.LastVisitedAt;
                }
                if (!ReferenceEquals(text, previous))
                {
                    sameTimestamp &= i == 0;
                    previous = text;
                    weight = RecencyWeight(entry, text, now, halfLife);
                }
                weights[i] = weight;
                total += weight;
            }

            double draw = options.ResolveRandomDouble();
            // All unvisited or all just visited. With weights 4 and 1
            // scaling is exact, including the original inclusive boundary.
            if (sameTimestamp && (weight == 4 || weight == 1))
                return candidates[ties[Math.Max(0, (int)Math.Ceiling(draw * count) - 1)]].dialogue;

            double selected = draw * total;
            for (int i = 0; i < count; i++)
            {
                selected -= weights[i];
                if (selected <= 0)
                    return candidates[ties[i]].dialogue;
            }
            return candidates[ties[count - 1]].dialogue;
        }

        private static void BindMemory(INeoIndexedDialogueMemoryStore store, TriggerEntry entry, long revision)
        {
            entry.memory = store.FindDialogueMemory(entry.dialogue.id);
            entry.memoryRevision = revision;
            entry.visits = null;
            entry.timestamp = null;
            // Keep the generated accessors' field bindings, never their
            // values. Custom stores always dispatch their own properties.
            if (store is GeneratedMemoryIndex index && entry.memory is NeoGeneratedClassValue view
                && index.IsGenerated(view) && view.BoundNode is { isDisposed: false } bound)
            {
                bound.TryGet(nameof(INeoDialogueMemory.VisitCount), out entry.visits);
                bound.TryGet(nameof(INeoDialogueMemory.LastVisitedAt), out entry.timestamp);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static double RecencyWeight(TriggerEntry entry, string? text, DateTime now, double halfLife)
        {
            if (string.IsNullOrEmpty(text))
                return 4;
            DateTime utc = entry.lastUtc;
            if (entry.lastVisit != text && !TryParseVisit(entry, text!, out utc))
                return 4;
            if (utc >= now)
                return 1;
            double age = (now - utc).TotalSeconds;
            return Math.Min(4, 1 + age / halfLife);
        }

        private static bool TryParseVisit(TriggerEntry entry, string text, out DateTime utc)
        {
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
                return false;
            // Other accepted formats (e.g. a time without a date) can depend
            // on the day of parsing.
            if (text.Length >= 20 && text[10] == 'T' && text[^1] == 'Z')
            {
                entry.lastVisit = text;
                entry.lastUtc = utc;
            }
            return true;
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

    public abstract class NeoRoutedDialogueGroup : NeoTriggerableDialogueGroup
    {
        protected NeoRoutedDialogueGroup(NeoDialoguesBase root, string groupId)
            : base(root, groupId) { }

        protected bool CanTriggerRoute(params object?[] records) =>
            root.RequestRoute(groupId, records, null, false, null);

        protected bool TryTriggerRoute(Action? onFinish, params object?[] records) =>
            root.RequestRoute(groupId, records, null, true, onFinish);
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
        internal readonly NeoDialoguesBase owner;
        internal readonly DialogueModel data;
        internal readonly object? trigger;
        internal readonly Action? onFinish;

        internal NeoDialogueRequest(NeoDialoguesBase owner, DialogueModel data, object? trigger, Action? onFinish)
        {
            this.owner = owner;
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
