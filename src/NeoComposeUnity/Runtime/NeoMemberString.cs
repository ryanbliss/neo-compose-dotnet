// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Wrapper for a String-typed member. Read-only — use
    /// <see cref="NeoMemberStringWritable"/> to mutate.
    /// </summary>
    public class NeoMemberString
        : NeoMember<StringMember, StringMemberValue>
    {
        public NeoMemberString(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership) { }

        public NeoMemberString(NeoClient client, StringMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership) { }

        /// <summary>
        /// The localized template with the member's text variables filled
        /// in, or the literal value. A leading ICU binding supplies named
        /// format arguments. Templates without bindings keep their placeholders
        /// for <see cref="NeoLocalization.FormatResolvedText"/>.
        /// </summary>
        public string? Text => ResolveText(value);

        public string? TextId
        {
            get
            {
                if (member.Format == NeoStringFormatKind.Plain)
                    return null;
                if (value?.neoLocalizationMode == NeoStringLocalizationMode.Literal)
                    return null;
                return string.IsNullOrEmpty(value?.value) ? null : value.value;
            }
        }

        protected string? ResolveText(StringMemberValue? row)
        {
            if (row?.value == null)
                return null;
            if (!IsLocalized(member, row))
                return FillsPlain(member, row) ? ResolveVariables(row) : row.value;
            if (member.textVariables == null)
                return client.ReadLocalization().ResolveTextTemplate(row.value);
            return ResolveVariables(row);
        }

        // Out of line, so a read through a member without variables keeps
        // nothing live across a call.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private string ResolveVariables(StringMemberValue row) =>
            NeoTextInterpolator.InterpolateMember(client, row.value!, member, row, NeoTextOwner.Of(this));

        /// <summary>
        /// The text this wrapper last filled, current or not. Only the
        /// wrapper <see cref="NeoMember.Create"/> builds for a member with
        /// text variables keeps one, so no other string wrapper is larger
        /// for it. Any other reads its text from the client's memo.
        /// </summary>
        internal virtual NeoKeptText? KeptText
        {
            get => null;
            set
            {
            }
        }

        /// <summary>Whether each owner of this row has its own wrapper.</summary>
        internal virtual bool OwnedByOne => false;

        /// <summary>The wrapper another owner of this row reads: this one, unless it has variables that read its owner.</summary>
        internal virtual NeoMemberString ForAnotherOwner() => this;

        /// <summary>Whether the committed row's text fills the member's variables.</summary>
        internal bool FillsText =>
            member.textVariables is not null
            && CommittedRow is StringMemberValue { value: not null } row
            && (IsLocalized(member, row) || FillsPlain(member, row));

        private protected override void OnListened(bool listened)
        {
            if (member.textVariables is null)
                return;
            if (listened)
                client.WatchText(this);
            else
                client.UnwatchText(this);
        }

        public override void Dispose()
        {
            if (member.textVariables is not null)
                client.UnwatchText(this);
            base.Dispose();
        }

        /// <summary>
        /// Fills the text, so that the client knows what its variables read
        /// and a watch hears it change. A text that fails still records its
        /// reads, and the listener's own read reports the failure.
        /// </summary>
        internal void ReadForWatch()
        {
            if (member.textVariables is null)
                return;
            // A script's reads can't enter the memo until its writes settle.
            if (!client.CanMemoizeGetters)
            {
                client.QueueFieldChange(Fill);
                return;
            }
            Fill();

            void Fill()
            {
                if (isDisposed)
                    return;
                try
                {
                    _ = Text;
                }
                catch (System.Exception)
                {
                }
            }
        }

        /// <summary>A string's text where no member declares text variables, such as a tuple's element.</summary>
        internal static string? ResolveText(NeoClient client, StringMember member, StringMemberValue? row)
        {
            if (row?.value == null)
                return null;
            if (!IsLocalized(member, row))
                return row.value;
            return client.ReadLocalization().ResolveTextTemplate(row.value);
        }

        /// <summary>A string's text where its member declares text variables, which read <paramref name="owner"/>.</summary>
        internal static string? ResolveText(NeoClient client, StringMember member, StringMemberValue row, in NeoTextOwner owner)
        {
            if (row.value == null)
                return null;
            if (!IsLocalized(member, row) && !FillsPlain(member, row))
                return row.value;
            return NeoTextInterpolator.InterpolateMember(client, row.value, member, row, owner);
        }

        /// <summary>Whether the row's value is a text id, which a read resolves, instead of the text itself.</summary>
        internal static bool IsLocalized(StringMember member, StringMemberValue row) =>
            member.Format != NeoStringFormatKind.Plain && row.neoLocalizationMode != NeoStringLocalizationMode.Literal;

        /// <summary>
        /// Whether a row <see cref="IsLocalized"/> refuses still fills the
        /// member's variables: a Plain <c>.RichText</c> literal. A runtime
        /// write is a Literal and keeps its text as written.
        /// </summary>
        internal static bool FillsPlain(StringMember member, StringMemberValue row) =>
            member.textVariables != null
            && member.Format == NeoStringFormatKind.Plain
            && row.neoLocalizationMode != NeoStringLocalizationMode.Literal;
    }

    /// <summary>The wrapper of a String member with text variables: it keeps the text it last filled.</summary>
    internal sealed class NeoMemberTemplatedString : NeoMemberString
    {
        private NeoKeptText? keptText;

        internal NeoMemberTemplatedString(NeoClient client, StringMember member, string? overrideValueId)
            : base(client, member, overrideValueId) { }

        internal override NeoKeptText? KeptText
        {
            get => keptText;
            set => keptText = value;
        }

        internal override bool OwnedByOne => true;

        internal override NeoMemberString ForAnotherOwner() =>
            new NeoMemberTemplatedString(client, member, overrideValueId);
    }

    /// <summary>
    /// Writeable variant of <see cref="NeoMemberString"/>.
    /// </summary>
    public class NeoMemberStringWritable : NeoMemberString
    {
        public NeoMemberStringWritable(NeoClient client, string memberId, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, memberId, overrideValueId, ownership) { }

        public NeoMemberStringWritable(NeoClient client, StringMember member, string? overrideValueId, NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership) { }

        /// <summary>
        /// Sets the underlying string. Clone-on-writes the existing value
        /// row (shadowing the authored default at its stable id) when one
        /// is bound; otherwise mints a fresh row and binds it through the
        /// parent container.
        /// </summary>
        public void Set(string? newValue)
        {
            SetLiteralOverride(newValue);
        }

        public void SetLiteralOverride(string? newValue)
        {
            if (member.Requirement == NeoMemberRequirementKind.Required && newValue is null)
            {
                throw new System.ArgumentNullException(
                    nameof(newValue),
                    $"Cannot be null when {nameof(member)} requirement is Required");
            }
            NeoTimestamp nowIso = NeoTimestamp.Now();

            var writable = EnsureWritableValue();
            if (writable is not null)
            {
                writable.value = newValue;
                writable.neoLocalizationMode = NeoStringLocalizationMode.Literal;
                writable.updatedAt = nowIso;
                PublishWritableValue(writable);
                // No NotifyChanged() here — the write above already raised it
                // through this node's own OnValueIdChainChanged. See that
                // method's remarks.
                return;
            }

            StringMemberValue newRow = new()
            {
                id = System.Guid.NewGuid().ToString(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = newValue,
                neoLocalizationMode = NeoStringLocalizationMode.Literal,
            };
            BindNewValue(newRow);
            NotifyChanged();
        }

        /// <summary>
        /// Drops this node's Save/Session shadow so it reverts to the
        /// authored default (the overlay falls through to the asset row).
        /// </summary>
        public void ClearOverride()
        {
            if (ownership == NeoValueOwnership.Asset)
                return;
            string? id = valueId;
            if (id is null)
                return;
            client.RemoveWritableShadow(ownership, id);
        }
    }

    /// <summary>Writeable variant of <see cref="NeoMemberTemplatedString"/>.</summary>
    internal sealed class NeoMemberTemplatedStringWritable : NeoMemberStringWritable
    {
        private NeoKeptText? keptText;

        internal NeoMemberTemplatedStringWritable(NeoClient client, StringMember member, string? overrideValueId, NeoValueOwnership ownership)
            : base(client, member, overrideValueId, ownership) { }

        internal override NeoKeptText? KeptText
        {
            get => keptText;
            set => keptText = value;
        }

        internal override bool OwnedByOne => true;

        internal override NeoMemberString ForAnotherOwner() =>
            new NeoMemberTemplatedStringWritable(client, member, overrideValueId, ownership);
    }
}
