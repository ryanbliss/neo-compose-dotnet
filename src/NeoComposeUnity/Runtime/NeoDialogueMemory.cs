// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;

namespace NeoCompose.Runtime
{
    internal readonly struct NeoDialogueMemoryPointer
    {
        public string dialogueId
        {
            get;
        }
        public string? textNodeId
        {
            get;
        }
        public string? optionId
        {
            get;
        }

        public NeoDialogueMemoryPointer(
            string dialogueId,
            string? textNodeId,
            string? optionId)
        {
            this.dialogueId = dialogueId;
            this.textNodeId = textNodeId;
            this.optionId = optionId;
        }
    }

    internal static class NeoDialogueMemoryQueries
    {
        public static int VisitCount(INeoDialogueMemoryStore? memoryStore, string pointer)
        {
            if (memoryStore == null || !TryParsePointer(pointer, out var parsed))
                return 0;
            var dialogueMemory = memoryStore.FindDialogueMemory(parsed.dialogueId);
            if (dialogueMemory is null)
                return 0;
            if (parsed.textNodeId is null)
                return dialogueMemory.VisitCount;
            var textNodeMemory = dialogueMemory.FindTextNodeMemory(parsed.textNodeId);
            if (textNodeMemory is null)
                return 0;
            if (parsed.optionId is null)
                return textNodeMemory.VisitCount;
            return textNodeMemory.HasChoice(parsed.optionId) ? 1 : 0;
        }

        public static bool HasVisited(INeoDialogueMemoryStore? memoryStore, string pointer)
        {
            return VisitCount(memoryStore, pointer) > 0;
        }

        public static bool TryParsePointer(
            object? pointer,
            out NeoDialogueMemoryPointer parsed)
        {
            parsed = default;
            if (pointer is not string text)
                return false;
            int first = text.IndexOf(',');
            if (first < 0)
            {
                string id = text.Trim();
                if (id.Length == 0)
                    return false;
                parsed = new NeoDialogueMemoryPointer(id, null, null);
                return true;
            }

            var dialogue = text.AsSpan(0, first).Trim();
            var node = text.AsSpan(first + 1);
            int second = node.IndexOf(',');
            ReadOnlySpan<char> option = default;
            if (second >= 0)
            {
                option = node.Slice(second + 1).Trim();
                node = node.Slice(0, second);
            }
            node = node.Trim();
            if (dialogue.IsEmpty || option.IndexOf(',') >= 0 || (!option.IsEmpty && node.IsEmpty))
                return false;
            parsed = new NeoDialogueMemoryPointer(dialogue.ToString(),
                node.IsEmpty ? null : node.ToString(),
                option.IsEmpty ? null : option.ToString());
            return true;
        }
    }

    public interface INeoDialogueMemoryStore
    {
        INeoDialogueMemory GetOrCreateDialogueMemory(string dialogueId);
        INeoDialogueMemory? FindDialogueMemory(string dialogueId);
    }

    public interface INeoDialogueMemory
    {
        int VisitCount
        {
            get; set;
        }
        string? LastVisitedAt
        {
            get; set;
        }
        INeoTextNodeMemory GetOrCreateTextNodeMemory(string textNodeId);
        INeoTextNodeMemory? FindTextNodeMemory(string textNodeId);
    }

    public interface INeoTextNodeMemory
    {
        int VisitCount
        {
            get; set;
        }
        string? LastVisitedAt
        {
            get; set;
        }
        string? MostRecentChoiceId
        {
            get; set;
        }
        bool HasChoice(string choiceId);
        void AddChoice(string choiceId, string createdAt);
    }
}
