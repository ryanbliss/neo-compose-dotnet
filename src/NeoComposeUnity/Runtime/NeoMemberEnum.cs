// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime.Json;
using JsonEnum = NeoCompose.Runtime.Json.Enum;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Wrapper for an Enum-typed member. The stored value is a
    /// <see cref="ArrayMemberValue"/> whose <c>value</c> is the
    /// list of selected option ids. Options live on the linked
    /// <see cref="JsonEnum"/> (resolved via
    /// <see cref="EnumMember.enumId"/>) — they're static metadata,
    /// not children.
    /// </summary>
    public class NeoMemberEnum
        : NeoMember<EnumMember, ArrayMemberValue>
    {
        protected JsonEnum enumDef;

        public NeoMemberEnum(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership)
        {
            enumDef = ResolveEnum();
        }

        public NeoMemberEnum(NeoClient client, EnumMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership)
        {
            enumDef = ResolveEnum();
        }

        /// <summary>
        /// Returns the currently-selected option ids. Empty array when
        /// nothing is set; never null. This is the stored array, which a
        /// write replaces and nothing edits: copy it before changing it.
        /// </summary>
        public string[] Selected() => value?.value ?? System.Array.Empty<string>();

        /// <summary>
        /// Returns the linked <see cref="EnumOption"/> for an id, or
        /// throws if the id isn't a known option of this enum.
        /// </summary>
        public EnumOption GetOption(string optionId)
        {
            if (!enumDef.options.TryGetValue(optionId, out EnumOption match))
            {
                throw new System.Collections.Generic.KeyNotFoundException(
                    $"Enum {enumDef.id} has no option '{optionId}'");
            }
            return match;
        }

        public string GetOptionText(string optionId)
        {
            return client.Localization.ResolveText(GetOption(optionId).text);
        }

        private JsonEnum ResolveEnum()
        {
            if (!client.TryGetEnum(member.enumId, out JsonEnum? match))
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(member.enumId),
                    $"No enum for {nameof(member)}.{nameof(member.enumId)} {member.enumId}");
            }
            return match;
        }
    }

    public class NeoMemberEnumWritable : NeoMemberEnum
    {
        public NeoMemberEnumWritable(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership) { }

        public NeoMemberEnumWritable(NeoClient client, EnumMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership) { }

        /// <summary>
        /// Overwrites the selected option ids. Each id is validated
        /// against the linked enum's options. In single-select mode, only the
        /// first id in <paramref name="optionIds"/> is honored. The ids are
        /// copied, so the caller keeps its array.
        /// </summary>
        public void Set(string[]? optionIds) => Set(optionIds, owned: false);

        /// <param name="owned">Whether the caller hands over <paramref name="optionIds"/>, which then stores without a copy.</param>
        internal void Set(string[]? optionIds, bool owned)
        {
            if (member.Requirement == NeoMemberRequirementKind.Required && optionIds is null)
            {
                throw new System.ArgumentNullException(
                    nameof(optionIds),
                    $"Cannot be null when {nameof(member)} requirement is Required");
            }
            // A required multi-select holds a set of options; empty is its rest state.
            if (member.Requirement == NeoMemberRequirementKind.Required
                && member.Selection != NeoMemberSelectionKind.Multi
                && optionIds!.Length == 0)
            {
                throw new System.ArgumentException(
                    $"Cannot be empty when {nameof(member)} requirement is Required",
                    nameof(optionIds));
            }

            string[]? normalized = optionIds;
            if (normalized is not null)
            {
                if (member.Selection != NeoMemberSelectionKind.Multi && normalized.Length > 1)
                {
                    normalized = new[] { normalized[0] };
                }
                else if (!owned)
                {
                    // A stored array is never edited, so readers key what
                    // they derive from it by the array itself.
                    normalized = (string[])normalized.Clone();
                }
                foreach (var id in normalized)
                {
                    if (!enumDef.options.ContainsKey(id))
                    {
                        throw new System.ArgumentException(
                            $"Enum {enumDef.id} has no option '{id}'", nameof(optionIds));
                    }
                }
            }

            NeoTimestamp nowIso = NeoTimestamp.Now();

            var writable = EnsureWritableValue();
            if (writable is not null)
            {
                writable.value = normalized;
                writable.updatedAt = nowIso;
                PublishWritableValue(writable);
                // No NotifyChanged() here — the write above already raised it
                // through this node's own OnValueIdChainChanged. See that
                // method's remarks.
                return;
            }

            ArrayMemberValue newRow = new()
            {
                id = System.Guid.NewGuid().ToString(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = normalized,
            };
            BindNewValue(newRow);
            NotifyChanged();
        }
    }
}
