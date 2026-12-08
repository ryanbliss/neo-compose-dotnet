// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    /// <summary>
    /// T884. The declaration files of <c>@neo/contracts</c>: which value a
    /// member's override chain gives a field, through
    /// <see cref="NeoMemberShapeResolution.ResolveAll"/> and
    /// <see cref="MemberChainResolvedFields"/>; where a declared storage is
    /// placed under a held one (<see cref="NeoMemberStorageResolution.ChildOwnership"/>)
    /// and a static under its class's constraint
    /// (<c>NeoClient.ResolveStaticOwnership</c>); and the
    /// export's member kinds, storage kinds and schema version
    /// (<see cref="MemberKind"/>, <see cref="NeoMemberStorage"/> and
    /// <see cref="NeoProjectExportContract.CurrentSchemaVersion"/>).
    /// </summary>
    public partial class NeoVectorParityTests
    {
        private const string MemberChainFile = "member-chain.json";
        private const string StoragePlacementFile = "storage-placement.json";
        private const string ExportTablesFile = "export-tables.json";

        /// <summary>
        /// The enum axes the SDK resolves along a chain into
        /// <see cref="NeoResolvedMemberShape"/>, by their wire names. With
        /// <see cref="MemberChainResolvedFields.ResolutionFields"/> they are
        /// every field the two chain entries resolve.
        /// </summary>
        private static readonly Dictionary<string, Func<NeoResolvedMemberShape, int?>> ShapeAxes =
            new Dictionary<string, Func<NeoResolvedMemberShape, int?>>(StringComparer.Ordinal)
            {
                ["requirement"] = shape => (int)shape.Requirement,
                ["mutability"] = shape => (int)shape.Mutability,
                ["modifier"] = shape => (int)shape.Modifier,
                ["access"] = shape => (int)shape.Access,
                ["storage"] = shape => (int)shape.Storage,
                ["format"] = shape => (int)shape.Format,
                ["searchBy"] = shape => (int)shape.SearchBy,
                ["keyKind"] = shape => (int)shape.DictionaryKeyKind,
                ["listKind"] = shape => (int)shape.ListKind,
                ["payload"] = shape => (int)shape.Payload,
                ["selection"] = shape => (int)shape.Selection,
                ["dispatch"] = shape => (int)shape.Dispatch,
                ["bodyMode"] = shape => (int)shape.BodyMode,
                ["effect"] = shape => (int)shape.Effect,
                ["distribution"] = shape => (int?)shape.Distribution,
            };

        /// <summary>
        /// Each case's records are read as the SDK reads an export's members
        /// (<see cref="JsonMember"/>'s converter), resolved together with
        /// <see cref="NeoMemberShapeResolution.ResolveAll"/>, and each field
        /// the case names is read from the case's member's resolved shape:
        /// an enum axis as its ordinal, a chain-resolved field as the record
        /// it came from writes it. A field no record states is <c>none</c>,
        /// as is a stated null: the SDK holds no value for either. An enum
        /// axis no record states is its ordinal 0, the value the export
        /// omits; only distribution, which stays absent until the member's
        /// kind decides it, is <c>none</c>. A field neither entry resolves
        /// (the SDK reads <c>returnTypeInfo</c> and <c>argumentTypes</c>
        /// along a chain by other readers, and has no <c>system</c>) is not
        /// compared: the test names it and counts the cases that state it.
        /// </summary>
        [Test]
        public void MemberChainsAgreeWithNeoMemberShapeResolution()
        {
            JObject vectors = ReadVectors(MemberChainFile, "neo-vectors/member-chain/1");
            var cases = new List<VectorCase>();
            var unresolved = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                var records = (JObject)testCase["members"]!;
                string id = testCase.Value<string>("id")!;
                var stated = (JObject)testCase["stated"]!;
                var named = new List<string>();
                foreach (JProperty field in stated.Properties())
                {
                    named.Add(field.Name);
                }
                foreach (JToken field in (JArray)testCase["unstated"]!)
                {
                    named.Add(field.Value<string>()!);
                }
                var fields = new List<string>();
                foreach (string field in named)
                {
                    if (ShapeAxes.ContainsKey(field) || MemberChainResolvedFields.IndexOf(field) >= 0)
                    {
                        fields.Add(field);
                    }
                    else
                    {
                        unresolved.TryGetValue(field, out int count);
                        unresolved[field] = count + 1;
                    }
                }
                fields.Sort(StringComparer.Ordinal);
                cases.Add(new VectorCase(
                    testCase.Value<string>("name")!,
                    ExpectedChainAnswer(fields, stated),
                    () => ChainAnswer(records, id, fields)));
            }
            var notCompared = new List<string>();
            foreach (KeyValuePair<string, int> pair in unresolved)
            {
                notCompared.Add($"{pair.Key} in {pair.Value.ToString(CultureInfo.InvariantCulture)} cases");
            }
            string note = $"{MemberChainFile}: fields neither entry resolves, not compared: "
                + (notCompared.Count == 0 ? "none" : string.Join(", ", notCompared));
            TestContext.Progress.WriteLine(note);
            TestContext.WriteLine(note);
            RunCases(MemberChainFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        /// <summary>
        /// A declared storage under a held one through
        /// <see cref="NeoMemberStorageResolution.ChildOwnership"/>, and a
        /// static under its class's <c>allowedStorage</c> through
        /// <c>NeoClient.ResolveStaticOwnership</c>. The
        /// SDK's Asset ownership is the contract's Immutable storage.
        /// </summary>
        [Test]
        public void StoragePlacementAgreesWithTheOwnershipRules()
        {
            JObject vectors = ReadVectors(StoragePlacementFile, "neo-vectors/storage-placement/1");
            var cases = new List<VectorCase>();
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                string name = testCase.Value<string>("name")!;
                string placed = testCase.Value<string>("placed")!;
                if (testCase["declared"] is { } declared && testCase["holder"] is { } holder)
                {
                    string declaredName = declared.Value<string>()!;
                    string holderName = holder.Value<string>()!;
                    cases.Add(new VectorCase(
                        name,
                        placed,
                        () => OwnershipName(NeoMemberStorageResolution.ChildOwnership(
                            StorageNamed(declaredName),
                            OwnershipNamed(holderName)))));
                }
                else if (testCase.TryGetValue("constraint", out JToken? constraint))
                {
                    string? constraintName = constraint.Type == JTokenType.Null ? null : constraint.Value<string>();
                    cases.Add(new VectorCase(name, placed, () => StaticPlacement(constraintName)));
                }
                else
                {
                    cases.Add(new VectorCase(name, "the case names neither a declared storage and holder nor a static's constraint"));
                }
            }
            RunCases(StoragePlacementFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        /// <summary>
        /// Each kind of the member and storage tables by name and by ordinal:
        /// the SDK's ordinal of the case's name and the SDK's name at the
        /// case's ordinal. Each name only the SDK's enum holds is checked
        /// too, as an added case named <c>sdk: member kind X</c> or
        /// <c>sdk: storage kind X</c>, so a kind only one side names fails.
        /// The schema case reads the SDK's one accepted export version.
        /// </summary>
        [Test]
        public void ExportTablesAgreeWithTheSdkEnums()
        {
            JObject vectors = ReadVectors(ExportTablesFile, "neo-vectors/export-tables/1");
            var cases = new List<VectorCase>();
            var named = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
            {
                ["member-kind"] = new HashSet<string>(StringComparer.Ordinal),
                ["storage-kind"] = new HashSet<string>(StringComparer.Ordinal),
            };
            foreach (JObject testCase in (JArray)vectors["cases"]!)
            {
                string name = testCase.Value<string>("name")!;
                string table = testCase.Value<string>("table")!;
                switch (table)
                {
                    case "export-schema":
                        cases.Add(new VectorCase(
                            name,
                            "schema " + testCase.Value<int>("version").ToString(CultureInfo.InvariantCulture),
                            () => "schema " + NeoProjectExportContract.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)));
                        break;
                    case "member-kind":
                    case "storage-kind":
                        {
                            string kind = testCase.Value<string>("kind")!;
                            int ordinal = testCase.Value<int>("ordinal");
                            Type type = table == "member-kind" ? typeof(MemberKind) : typeof(NeoMemberStorage);
                            named[table].Add(kind);
                            cases.Add(new VectorCase(
                                name,
                                TableAnswer(kind, ordinal.ToString(CultureInfo.InvariantCulture), ordinal.ToString(CultureInfo.InvariantCulture), kind),
                                () => SdkTableAnswer(type, kind, ordinal)));
                            break;
                        }
                    default:
                        cases.Add(new VectorCase(name, $"no SDK table for '{table}'"));
                        break;
                }
            }
            AddSdkOnlyNames(cases, "member-kind", "member kind", typeof(MemberKind), named["member-kind"]);
            AddSdkOnlyNames(cases, "storage-kind", "storage kind", typeof(NeoMemberStorage), named["storage-kind"]);
            RunCases(ExportTablesFile, cases, ((JArray)vectors["cases"]!).Count);
        }

        // ------------------------------------------------------------------
        // Member chains.
        // ------------------------------------------------------------------

        private const string NoValue = "none";

        private static string ExpectedChainAnswer(List<string> fields, JObject stated)
        {
            var parts = new List<string>();
            foreach (string field in fields)
            {
                string answer;
                if (stated.TryGetValue(field, out JToken? value))
                {
                    answer = value.Type == JTokenType.Null ? NoValue : value.ToString(Formatting.None);
                }
                else if (ShapeAxes.ContainsKey(field) && field != "distribution")
                {
                    answer = "0";
                }
                else
                {
                    answer = NoValue;
                }
                parts.Add($"{field} {answer}");
            }
            return string.Join("; ", parts);
        }

        private static string ChainAnswer(JObject records, string id, List<string> fields)
        {
            var members = new Dictionary<string, JsonMember>(StringComparer.Ordinal);
            foreach (JProperty record in records.Properties())
            {
                members.Add(record.Name, JsonConvert.DeserializeObject<JsonMember>(record.Value.ToString(Formatting.None))!);
            }
            NeoMemberShapeResolution.ResolveAll(members);
            if (!members.TryGetValue(id, out JsonMember? member))
            {
                throw new InvalidOperationException($"The case holds no member '{id}'");
            }
            NeoResolvedMemberShape shape = member.resolvedShape
                ?? throw new InvalidOperationException($"ResolveAll left '{id}' unresolved");

            var parts = new List<string>();
            foreach (string field in fields)
            {
                parts.Add($"{field} {ChainFieldAnswer(members, records, shape, field)}");
            }
            return string.Join("; ", parts);
        }

        private static string ChainFieldAnswer(
            Dictionary<string, JsonMember> members,
            JObject records,
            NeoResolvedMemberShape shape,
            string field)
        {
            if (ShapeAxes.TryGetValue(field, out Func<NeoResolvedMemberShape, int?>? axis))
            {
                int? ordinal = axis(shape);
                return ordinal is null ? NoValue : ordinal.Value.ToString(CultureInfo.InvariantCulture);
            }
            shape.TryGetChainResolvedValue(MemberChainResolvedFields.IndexOf(field), out object? value);
            return value is null ? NoValue : RecordText(members, records, field, value);
        }

        /// <summary>
        /// The SDK's value as the record it came from writes it: the record
        /// holding that very object, else one whose own value serializes the
        /// same. A value no record holds is written as the SDK serializes it.
        /// </summary>
        private static string RecordText(
            Dictionary<string, JsonMember> members,
            JObject records,
            string field,
            object value)
        {
            string? serialized = Serialized(value);
            string? match = null;
            foreach (KeyValuePair<string, JsonMember> pair in members)
            {
                if (!pair.Value.TryReadOriginalChainResolvedField(field, out object? own)
                    || own is null
                    || records[pair.Key]?[field] is not JToken raw)
                {
                    continue;
                }
                if (ReferenceEquals(own, value))
                {
                    return raw.ToString(Formatting.None);
                }
                if (match is null && serialized is not null && Serialized(own) == serialized)
                {
                    match = raw.ToString(Formatting.None);
                }
            }
            return match ?? $"unmatched {serialized ?? value.ToString()}";
        }

        private static string? Serialized(object value)
        {
            try
            {
                return JsonConvert.SerializeObject(value, Formatting.None);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Storage placement.
        // ------------------------------------------------------------------

        private static NeoMemberStorage StorageNamed(string name)
        {
            if (!System.Enum.TryParse(name, false, out NeoMemberStorage storage)
                || !System.Enum.IsDefined(typeof(NeoMemberStorage), storage))
            {
                throw new InvalidOperationException($"NeoMemberStorage names no '{name}'");
            }
            return storage;
        }

        private static NeoValueOwnership OwnershipNamed(string name)
        {
            return name switch
            {
                "Immutable" => NeoValueOwnership.Asset,
                "Save" => NeoValueOwnership.Save,
                "Session" => NeoValueOwnership.Session,
                "User" => NeoValueOwnership.User,
                _ => throw new InvalidOperationException($"No held ownership is named '{name}'"),
            };
        }

        private static string OwnershipName(NeoValueOwnership ownership)
        {
            return ownership == NeoValueOwnership.Asset ? "Immutable" : ownership.ToString();
        }

        /// <summary>
        /// A client whose class <c>Holder</c> states <paramref name="constraint"/>
        /// as its <c>allowedStorage</c> (none: the field omitted) and declares
        /// one static Int member with no storage of its own.
        /// </summary>
        private static string StaticPlacement(string? constraint)
        {
            ProjectData data = RootData(out NeoSchemaClass _);
            var holder = new NeoSchemaClass
            {
                id = "class-holder",
                projectId = ProjectId,
                name = "Holder",
                schema = new Dictionary<string, string> { ["Count"] = "static-count" },
            };
            if (constraint is not null)
            {
                holder.allowedStorage = StorageNamed(constraint);
            }
            data.classes[holder.id] = holder;
            JsonMember member = EntryMember(nameof(MemberKind.Int), "static-count");
            member.name = "Count";
            member.Modifier = NeoMemberModifierKind.Static;
            data.members[member.id] = member;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data.WithUserRoot());
            if (!client.TryGetMember("static-count", out JsonMember? loaded))
            {
                throw new InvalidOperationException("The client holds no member 'static-count'");
            }
            return OwnershipName(client.ResolveStaticOwnership(loaded));
        }

        // ------------------------------------------------------------------
        // Export tables.
        // ------------------------------------------------------------------

        private static string TableAnswer(string kind, string ordinalOfKind, string ordinal, string kindAtOrdinal)
        {
            return $"{kind} is {ordinalOfKind}; {ordinal} is {kindAtOrdinal}";
        }

        private static string SdkTableAnswer(Type type, string kind, int ordinal)
        {
            string ordinalOfKind = "unnamed";
            foreach (object value in System.Enum.GetValues(type))
            {
                if (System.Enum.GetName(type, value) == kind)
                {
                    ordinalOfKind = Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                }
            }
            string kindAtOrdinal = System.Enum.IsDefined(type, ordinal)
                ? System.Enum.GetName(type, ordinal)!
                : "unnamed";
            return TableAnswer(kind, ordinalOfKind, ordinal.ToString(CultureInfo.InvariantCulture), kindAtOrdinal);
        }

        private static void AddSdkOnlyNames(List<VectorCase> cases, string table, string label, Type type, HashSet<string> named)
        {
            foreach (object value in System.Enum.GetValues(type))
            {
                string kind = System.Enum.GetName(type, value)!;
                if (named.Contains(kind))
                {
                    continue;
                }
                int ordinal = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                cases.Add(new VectorCase(
                    $"sdk: {label} {kind}",
                    $"{table} has no {kind}",
                    () => $"{table} has {kind} as {ordinal.ToString(CultureInfo.InvariantCulture)}",
                    inFile: false));
            }
        }
    }
}
