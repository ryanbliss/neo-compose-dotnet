// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assets.Scripts.Neo;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    /// <summary>
    /// P108 Set members: the generated SDK wrappers (§5) over the synth
    /// fixture, and the evaluator's Set semantics (§4.3) over a hand-built
    /// project.
    /// </summary>
    public class NeoSetTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";

        private static TestProjectNeo LoadGeneratedClient()
        {
            var stack = NeoTestSaveStack.Create(File.ReadAllText(Path.Combine(PackageRoot, "synth-example.json")));
            return new TestProjectNeo(NeoTestSaveStack.LoadSynchronously(stack.Synchronizer));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SymmetricDifferenceDeduplicatesInputAcrossEmptySet(bool initiallyPopulated)
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.Lucky;
            set.Clear();
            if (initiallyPopulated)
                set.Add(1);
            set.SymmetricExceptWith(initiallyPopulated ? new[] { 1, 2, 2 } : new[] { 2, 2 });
            CollectionAssert.AreEquivalent(new[] { 2 }, set);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GenericSymmetricDifferenceDeduplicatesInputAcrossEmptySet(bool initiallyPopulated)
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.VectorBag.Tags;
            set.Clear();
            var first = new NeoVector2(1f, 2f);
            var second = new NeoVector2(3f, 4f);
            if (initiallyPopulated)
                set.Add(first);
            set.SymmetricExceptWith(initiallyPopulated
                ? new[] { first, second, new NeoVector2(3f, 4f) }
                : new[] { second, new NeoVector2(3f, 4f) });
            Assert.That(set.Count, Is.EqualTo(1));
            Assert.That(set.Single().Value, Is.EqualTo(new Vector2(3f, 4f)));
        }

        [Test]
        public void GeneratedSetCopiesAndRemovesMatchesWithOneNotification()
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.Lucky;
            set.UnionWith(new[] { 3, 7, 9 });
            INeoReadOnlySet<int> view = set.AsReadOnly();
            Assert.IsFalse(view.TryWritable(out _));
            Assert.IsFalse(view is ISet<int>);
            var copy = new int[3];
            view.CopyTo(copy);
            CollectionAssert.AreEqual(new[] { 3, 7, 9 }, copy);
            set.CopyTo(copy, 1, 2);
            CollectionAssert.AreEqual(new[] { 3, 3, 7 }, copy);
            Assert.Throws<ArgumentNullException>(() => view.CopyTo(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => view.CopyTo(copy, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => view.CopyTo(copy, 0, -1));
            Assert.Throws<ArgumentException>(() => view.CopyTo(copy, 2, 2));
            view.CopyTo(copy, copy.Length, 0);
            CollectionAssert.AreEqual(new[] { 3, 3, 7 }, copy);

            var changes = 0;
            using var subscription = set.OnChanged((_, _) => changes++);
            Assert.Throws<ArgumentNullException>(() => set.RemoveWhere(null!));
            Assert.AreEqual(2, set.RemoveWhere(item => item > 5));
            Assert.AreEqual(0, set.RemoveWhere(item => item > 5));
            Assert.AreEqual(1, changes);
            Assert.IsTrue(view.SetEquals(new[] { 3 }));
            Assert.IsTrue(view.Overlaps(FirstOnly(3)));
            Assert.IsFalse(view.IsSupersetOf(FirstOnly(4)));

            static IEnumerable<int> FirstOnly(int item)
            {
                yield return item;
                throw new InvalidOperationException("Read past a decisive entry.");
            }
        }

        [Test]
        public void RemoveWhereExposesEarlierRemovalsAndCountsOnlyItsOwnChanges()
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.Lucky;
            set.UnionWith(new[] { 3, 7 });
            var view = set.AsReadOnly();
            var counts = new List<int>();
            using var subscription = set.OnChanged((_, _) => counts.Add(view.Count));

            Assert.That(set.RemoveWhere(_ => view.Count == 2), Is.EqualTo(1));
            CollectionAssert.AreEqual(new[] { 7 }, view);
            Assert.That(set.RemoveWhere(item => set.Remove(item)), Is.Zero);
            Assert.That(view.Count, Is.Zero);
            CollectionAssert.AreEqual(new[] { 1, 0 }, counts);
        }

        [Test]
        public void RemoveWhereFindsAnEqualReplacementAfterClear()
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.Lucky;
            set.UnionWith(new[] { 1, 2, 3 });
            int removed = set.RemoveWhere(item =>
            {
                if (item == 2)
                {
                    set.Clear();
                    set.Add(8);
                    set.Add(3);
                }
                return true;
            });
            Assert.AreEqual(2, removed);
            CollectionAssert.AreEqual(new[] { 8 }, set);
        }

        [Test]
        public void RemoveWhereRemovesTheFirstEqualStoredEntry()
        {
            var data = BuildProjectData();
            ((NumberMemberValue)data.values["lucky-3"]).value = 1;
            ((NumberMemberValue)data.values["lucky-7"]).value = 11;
            using var script = ModuloSetScript(data);
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var set = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            Assert.AreEqual(1, set.RemoveWhere(item => item == 11));
            CollectionAssert.AreEqual(new[] { 11 }, set);
        }

        [Test]
        public void RemoveWhereExposesEarlierRemovalsToAWarmedGetter()
        {
            var data = BuildProjectData();
            var type = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var count = new NSPropertyMember
            {
                id = "lucky-count",
                projectId = "project-sets",
                name = "LuckyCount",
                kind = MemberKind.NSProperty,
                code = "Lucky.Count",
                returnTypeInfo = type,
                getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = type,
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new FunctionPointer
                            {
                                type = PointerKind.Function,
                                function = new CountFunction
                                {
                                    type = FunctionKind.Count,
                                    info = new FunctionCollectionOptionalBoolInfo { collectionPointer = Ref(LuckyValueId) },
                                },
                            },
                        },
                    },
                },
            };
            data.members.Add(count.id, count);
            using var script = new Script(data);
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var set = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            using var getter = new NeoMemberNSProperty(script.client, count, null, NeoValueOwnership.Save);
            int ReadCount()
            {
                var result = getter.Compute("root-save-value");
                result.ThrowIfFailed();
                return Convert.ToInt32(result.value);
            }

            Assert.AreEqual(2, ReadCount());
            Assert.AreEqual(2, ReadCount());
            Assert.AreEqual(1, set.RemoveWhere(_ => ReadCount() == 2));
            Assert.AreEqual(1, ReadCount());
            CollectionAssert.AreEqual(new[] { 7 }, set);
        }

        [Test]
        public void RemoveWhereRechecksMembershipAfterNestedWrites()
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.Lucky;
            set.UnionWith(new[] { 3, 7, 9 });
            var view = set.AsReadOnly();
            var visits = new List<int>();
            int changes = 0;
            using var subscription = set.OnChanged((_, _) => changes++);

            int removed = set.RemoveWhere(item =>
            {
                visits.Add(item);
                if (item == 7)
                {
                    Assert.IsFalse(view.Contains(3));
                    CollectionAssert.AreEqual(new[] { 7, 9 }, view);
                    Assert.AreEqual(1, set.RemoveWhere(value => value == 7));
                    Assert.IsTrue(set.Add(11));
                }
                return true;
            });

            Assert.AreEqual(2, removed);
            CollectionAssert.AreEqual(new[] { 3, 7, 9 }, visits);
            CollectionAssert.AreEqual(new[] { 11 }, view);
            Assert.AreEqual(1, changes);
        }

        [TestCase(32)]
        [TestCase(256)]
        public void RemoveWhereCompactsOnceEvenWhenEachPredicateReadsCount(int size)
        {
            var data = BuildProjectData();
            var ids = new string[size];
            for (int i = 0; i < size; i++)
            {
                string id = ids[i] = $"lucky-{i}";
                data.values[id] = new NumberMemberValue { id = id, value = i };
            }
            ((ArrayMemberValue)data.values[LuckyValueId]).value = ids;
            using var script = new Script(data);
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var set = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            var view = set.AsReadOnly();
            long before = script.client.WriteRevision;
            int remaining = size;
            int removed = set.RemoveWhere(item =>
            {
                Assert.AreEqual(remaining, view.Count);
                if (item % 2 != 0)
                    return false;
                remaining--;
                return true;
            });

            Assert.AreEqual(size / 2, removed);
            Assert.AreEqual(before + 1, script.client.WriteRevision);
            CollectionAssert.AreEqual(Enumerable.Range(0, size).Where(i => i % 2 != 0), view);
        }

        [Test]
        public void RemoveWherePublishesEarlierMatchesToSaveAndRawReads()
        {
            using var app = LoadGeneratedClient();
            var elements = app.Save.Elements;
            elements.UnionWith(new[] { Element.ice, Element.fire });
            Assert.AreEqual(1, elements.RemoveWhere(item =>
            {
                if (item == Element.ice)
                    return true;
                var ids = JObject.Parse(app.SerializeSaveData()).Descendants().OfType<JArray>()
                    .Select(array => array.Select(token => token.ToString()).ToArray())
                    .Single(array => array.Contains(Element.fire.OptionId()));
                CollectionAssert.AreEqual(new[] { Element.fire.OptionId() }, ids);
                return false;
            }));

            using var script = new Script(BuildProjectData());
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var set = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            Assert.AreEqual(1, set.RemoveWhere(item =>
            {
                if (item == 3)
                    return true;
                CollectionAssert.AreEqual(new[] { "lucky-7" }, script.EntryIds(LuckyValueId));
                return false;
            }));
        }

        [Test]
        public void RemoveWhereFlushesEarlierRemovalsWhenAPredicateThrows()
        {
            using var app = LoadGeneratedClient();
            var set = app.Save.Lucky;
            set.UnionWith(new[] { 3, 7, 9 });
            var counts = new List<int>();
            using var subscription = set.OnChanged((current, _) => counts.Add(current.Count));

            Assert.Throws<InvalidOperationException>(() => set.RemoveWhere(item =>
            {
                if (item == 9)
                    throw new InvalidOperationException("Predicate failed.");
                return true;
            }));
            CollectionAssert.AreEqual(new[] { 9 }, set);
            CollectionAssert.AreEqual(new[] { 1 }, counts);
            Assert.IsTrue(set.Remove(9));
            CollectionAssert.AreEqual(new[] { 1, 0 }, counts);
        }

        [Test]
        public void NeoSet_AddReturnsFalseOnADuplicateAndWritesNothing()
        {
            var app = LoadGeneratedClient();
            NeoSet<int> lucky = app.Save.Lucky;
            Assert.IsTrue(lucky.Add(3));
            Assert.IsTrue(lucky.Add(7));
            var changes = 0;
            using var subscription = lucky.OnChanged((_, _) => changes++);
            string before = app.SerializeSaveData();

            Assert.IsFalse(lucky.Add(3));

            Assert.AreEqual(0, changes);
            Assert.AreEqual(before, app.SerializeSaveData());
            CollectionAssert.AreEqual(new[] { 3, 7 }, lucky.ToArray());
            Assert.IsTrue(lucky.Contains(7));
            Assert.IsTrue(lucky.Remove(7));
            Assert.IsFalse(lucky.Remove(7));
            Assert.IsFalse(lucky.Contains(7));
            CollectionAssert.AreEqual(new[] { 3 }, lucky.ToArray());
        }

        [Test]
        public void NeoSet_AlgebraRemovesEntriesWithOneWrite()
        {
            var app = LoadGeneratedClient();
            NeoSet<int> lucky = app.Save.Lucky;
            lucky.UnionWith(new[] { 1, 2, 3, 4, 2 });
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, lucky.ToArray());
            var changes = 0;
            using var subscription = lucky.OnChanged((_, _) => changes++);

            lucky.ExceptWith(new[] { 1, 3, 9 });

            Assert.AreEqual(1, changes);
            CollectionAssert.AreEqual(new[] { 2, 4 }, lucky.ToArray());

            lucky.IntersectWith(new[] { 4, 5 });

            Assert.AreEqual(2, changes);
            CollectionAssert.AreEqual(new[] { 4 }, lucky.ToArray());

            lucky.ExceptWith(new[] { 9 });

            Assert.AreEqual(2, changes);
            Assert.IsTrue(lucky.SetEquals(new[] { 4, 4 }));
        }

        [Test]
        public void NeoSet_ValueEntriesComeBackAsReadOnlyWrappers()
        {
            var app = LoadGeneratedClient();
            NeoSet<NeoReadOnlyVector2> waypoints = app.Save.Waypoints;
            Assert.IsTrue(waypoints.Add(new NeoReadOnlyVector2(0f, 1f)));

            // -0 keys like 0 (§3).
            Assert.IsFalse(waypoints.Add(new NeoReadOnlyVector2(-0f, 1f)));

            NeoReadOnlyVector2 entry = waypoints.Single();
            Assert.IsNotInstanceOf<NeoVector2>(entry);
            Assert.AreEqual(new Vector2(0f, 1f), entry.Value);
        }

        [Test]
        public void GenericSet_BoundToAWritableWrapperRejectsEntryEdits()
        {
            var app = LoadGeneratedClient();
            NeoSet<NeoVector2> tags = app.Save.VectorBag.Tags;
            Assert.IsTrue(tags.Add(new NeoVector2(1f, 2f)));

            NeoVector2 entry = tags.Single();
            var error = Assert.Throws<InvalidOperationException>(() => entry.x = 5f);
            StringAssert.Contains("compares entries by value", error.Message);

            Assert.AreEqual(new Vector2(1f, 2f), tags.Single().Value);
            Assert.IsFalse(tags.Add(new NeoVector2(1f, 2f)));
        }

        [Test]
        public void NeoSet_ClassEntriesCompareByIdentity()
        {
            var app = LoadGeneratedClient();
            NeoSet<Hero> allies = app.Save.Allies;
            Assert.IsTrue(allies.Add(new Hero(Name: "Ann")));
            Hero ann = allies.Single();

            Assert.IsFalse(allies.Add(ann));
            Assert.IsTrue(allies.Add(new Hero(Name: "Ann")), "an equal-field Hero is a distinct entry");
            Assert.AreEqual(2, allies.Count);
            Assert.IsTrue(allies.Contains(ann));
        }

        private enum Wide
        {
            W0, W1, W2, W3, W4, W5, W6, W7, W8, W9, W10, W11, W12, W13, W14, W15,
            W16, W17, W18, W19, W20, W21, W22, W23, W24, W25, W26, W27, W28, W29, W30, W31,
            W32, W33, W34, W35, W36, W37, W38, W39, W40, W41, W42, W43, W44, W45, W46, W47,
        }

        private static readonly string[] WideIds = Enumerable.Range(0, 48).Select(i => "wide-" + i).ToArray();
        private static readonly Dictionary<string, Wide> WideById =
            Enumerable.Range(0, 48).ToDictionary(i => WideIds[i], i => (Wide)i);

        private static Wide WideOf(string id) => WideById[id];

        private static string WideId(Wide wide) => WideIds[(int)wide];

        /// <summary>
        /// The Elements member widened to 48 options, as a set of
        /// <see cref="Wide"/>, so long selections can be measured.
        /// </summary>
        private static NeoEnumSet<Wide> WideSet(TestProjectNeo app)
        {
            NeoEnumSet<Element> elements = app.Save.Elements;
            elements.Add(Element.fire);
            elements.Clear();
            var client = ((INeoCollectionView)elements).CollectionClient!;
            var node = (NeoMemberEnumWritable)((INeoCollectionView)elements).CollectionNode!;
            Assert.IsTrue(client.TryGetEnum(((EnumMember)node.member).enumId, out NeoCompose.Runtime.Json.Enum? declared));
            foreach (string id in WideIds)
                declared!.options[id] = new EnumOption { text = id };
            return new NeoEnumSet<Wide>(client, node, () => node, WideOf, WideId);
        }

        private static NeoReadOnlyEnumSet<Wide> DetachedWide(params int[] options) =>
            new(options.Select(i => WideIds[i]).ToArray(), WideOf, WideId);

        [Test]
        [Explicit("Enum set measurement; run by name.")]
        public void EnumSetMicroBenchmark()
        {
            using var app = LoadGeneratedClient();
            NeoEnumSet<Wide> set = WideSet(app);
            for (int i = 0; i < 40; i++)
                set.Add((Wide)i);
            NeoReadOnlyEnumSet<Wide> all = DetachedWide(Enumerable.Range(0, 48).ToArray());
            NeoReadOnlyEnumSet<Wide> low = DetachedWide(Enumerable.Range(0, 20).ToArray());
            NeoReadOnlyEnumSet<Wide> outside = DetachedWide(Enumerable.Range(40, 8).ToArray());
            NeoReadOnlyEnumSet<Wide> small = DetachedWide(0, 1, 2);

            void Time(string name, int reps, Func<int, bool> body)
            {
                int hits = 0;
                for (int i = 0; i < reps / 10; i++)
                    hits += body(i) ? 1 : 0;
                double best = double.MaxValue;
                for (int round = 0; round < 5; round++)
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < reps; i++)
                        hits += body(i) ? 1 : 0;
                    best = Math.Min(best, timer.Elapsed.TotalMilliseconds * 1e6 / reps);
                }
                TestContext.WriteLine($"EnumSetBench {name} ns/op={best:F1} hits={hits}");
            }

            Time("Contains40Hit", 200000, i => set.Contains((Wide)(i % 40)));
            Time("Contains40Miss", 200000, i => set.Contains((Wide)(40 + i % 8)));
            Time("TryGetValue40Hit", 200000, i => set.TryGetValue((Wide)(i % 40), out _));
            Time("AddPresent40", 200000, i => set.Add((Wide)(i % 40)));
            Time("RemoveAdd40", 4000, i => set.Remove((Wide)(i % 40)) && set.Add((Wide)(i % 40)));
            Time("IsSubsetOf40Of48", 20000, _ => set.IsSubsetOf(all));
            Time("IsSupersetOf40Of20", 20000, _ => set.IsSupersetOf(low));
            Time("Overlaps40Disjoint8", 20000, _ => set.Overlaps(outside));
            Time("SetEquals40", 20000, _ => set.SetEquals(all));
            Time("UnionWithPresent20", 20000, _ =>
            {
                set.UnionWith(low);
                return true;
            });
            Time("Contains3Hit", 200000, i => small.Contains((Wide)(i % 3)));
            Time("Contains3Miss", 200000, i => small.Contains((Wide)(3 + i % 3)));
            Assert.AreEqual(40, set.Count);
        }

        [Test]
        public void WideEnumSetMembershipFollowsEveryWrite()
        {
            using var app = LoadGeneratedClient();
            NeoEnumSet<Wide> set = WideSet(app);
            for (int i = 0; i < 40; i++)
                Assert.IsTrue(set.Add((Wide)i));
            Assert.IsFalse(set.Add(Wide.W7));
            Assert.IsTrue(set.Contains(Wide.W39));
            Assert.IsFalse(set.Contains(Wide.W40));
            NeoReadOnlyEnumSet<Wide> view = set.AsReadOnly();
            Assert.IsTrue(view.Contains(Wide.W7));
            long before = ((INeoCollectionView)set).CollectionClient!.WriteRevision;
            Assert.IsFalse(set.Remove(Wide.W45));
            Assert.IsFalse(set.Add(Wide.W3));
            Assert.AreEqual(before, ((INeoCollectionView)set).CollectionClient!.WriteRevision, "a no-op writes nothing");
            Assert.IsTrue(set.Remove(Wide.W7));
            Assert.IsFalse(set.Contains(Wide.W7));
            Assert.IsFalse(view.Contains(Wide.W7), "the read-only view sees the writable view's write");
            Assert.IsFalse(view.TryGetValue(Wide.W7, out _));
            Assert.IsTrue(set.Add(Wide.W45));
            Assert.IsTrue(view.TryGetValue(Wide.W45, out Wide found));
            Assert.AreEqual(Wide.W45, found);
            Assert.AreEqual(Wide.W45, set.Last(), "an added option enumerates last");

            // A write through another view replaces the array under this one.
            var other = new NeoEnumSet<Wide>(((INeoCollectionView)set).CollectionClient!,
                (NeoMemberEnumWritable)((INeoCollectionView)set).CollectionNode!,
                () => (NeoMemberEnumWritable)((INeoCollectionView)set).CollectionNode!, WideOf, WideId);
            Assert.IsTrue(other.Remove(Wide.W20));
            Assert.IsFalse(set.Contains(Wide.W20));
            Assert.IsTrue(other.Add(Wide.W7));
            Assert.IsTrue(set.Contains(Wide.W7));
            Assert.IsFalse(set.Add(Wide.W7));

            Assert.IsTrue(set.IsSupersetOf(DetachedWide(0, 1, 2)));
            Assert.IsFalse(set.IsSupersetOf(DetachedWide(0, 20)));
            Assert.IsTrue(set.IsSupersetOf(DetachedWide()));
            Assert.IsTrue(set.Overlaps(DetachedWide(46, 45)));
            Assert.IsFalse(set.Overlaps(DetachedWide(20, 46, 47)));
            Assert.IsFalse(set.Overlaps(DetachedWide()));
            Assert.IsTrue(set.IsSubsetOf(DetachedWide(Enumerable.Range(0, 48).ToArray())));
            Assert.IsFalse(set.IsSubsetOf(DetachedWide(Enumerable.Range(0, 40).ToArray())));
            Assert.IsTrue(set.SetEquals(set.ToArray()));
            Assert.IsTrue(set.IsSupersetOf(set));
            Assert.IsFalse(set.IsProperSupersetOf(set));
            Assert.IsTrue(set.IsProperSupersetOf(DetachedWide(0, 1, 2)));
            Assert.IsFalse(set.IsProperSupersetOf(DetachedWide(0, 20)));
            Assert.IsTrue(set.IsProperSupersetOf(DetachedWide()));
            Assert.IsTrue(set.IsProperSubsetOf(DetachedWide(Enumerable.Range(0, 48).ToArray())));

            set.SymmetricExceptWith(new[] { Wide.W0, Wide.W20, Wide.W20, Wide.W47 });
            Assert.IsFalse(set.Contains(Wide.W0));
            Assert.IsTrue(set.Contains(Wide.W20));
            Assert.IsTrue(set.Contains(Wide.W47));
            set.ExceptWith(new[] { Wide.W1, Wide.W2 });
            Assert.IsFalse(set.Contains(Wide.W1));
            set.IntersectWith(DetachedWide(3, 4, 47, 46));
            CollectionAssert.AreEqual(new[] { Wide.W3, Wide.W4, Wide.W47 }, set.ToArray());
            set.UnionWith(new[] { Wide.W46, Wide.W3, Wide.W0 });
            CollectionAssert.AreEqual(new[] { Wide.W3, Wide.W4, Wide.W47, Wide.W46, Wide.W0 }, set.ToArray());
            Assert.IsTrue(set.Contains(Wide.W0));
            set.Clear();
            Assert.IsFalse(set.Contains(Wide.W3));
            Assert.IsFalse(view.Contains(Wide.W3));
        }

        [Test]
        public void WideEnumSetReadsAnArgumentBeforeItsOwnSelection()
        {
            using var app = LoadGeneratedClient();
            NeoEnumSet<Wide> set = WideSet(app);
            for (int i = 0; i < 20; i++)
                set.Add((Wide)i);

            IEnumerable<Wide> RemovingTheLast()
            {
                set.Remove(Wide.W19);
                for (int i = 0; i < 19; i++)
                    yield return (Wide)i;
            }

            // As HashSet does: the selection compared is the one the argument left.
            Assert.IsTrue(set.IsSubsetOf(RemovingTheLast()));
            Assert.IsFalse(set.Contains(Wide.W19));
        }

        [Test]
        public void WideEnumSetKeepsItsOwnCopyOfWrittenIds()
        {
            using var app = LoadGeneratedClient();
            NeoEnumSet<Wide> set = WideSet(app);
            var node = (NeoMemberEnumWritable)((INeoCollectionView)set).CollectionNode!;
            string[] ids = WideIds.Take(20).ToArray();
            node.Set(ids);
            Assert.IsTrue(set.Contains(Wide.W5));

            ids[5] = WideIds[40];

            Assert.IsTrue(set.Contains(Wide.W5));
            Assert.IsFalse(set.Contains(Wide.W40));
            CollectionAssert.AreEqual(WideIds.Take(20).ToArray(), node.Selected());
        }

        [Test]
        public void OptionIndexFollowsWritesOfDistinctIdsOnly()
        {
            string[] ids = Enumerable.Range(0, NeoOptionIndex.MinimumLength).Select(i => "o" + i).ToArray();
            var index = new NeoOptionIndex(ids);
            Assert.IsTrue(index.Holds("o0"));
            Assert.IsTrue(index.Holds("o11"));
            Assert.IsFalse(index.Holds("o12"));

            string[] added = ids.Append("o12").ToArray();
            Assert.IsTrue(index.MoveTo(added, "o12", added: true));
            Assert.AreSame(added, index.Ids);
            Assert.IsTrue(index.Holds("o12"));

            string[] removed = added.Where(id => id != "o3").ToArray();
            Assert.IsTrue(index.MoveTo(removed, "o3", added: false));
            Assert.AreSame(removed, index.Ids);
            Assert.IsFalse(index.Holds("o3"));
            Assert.IsTrue(index.Holds("o4"));

            // A repeated id survives removing its first copy, so the index stays on the array it describes.
            string[] repeated = removed.Append("o4").ToArray();
            var held = new NeoOptionIndex(repeated);
            int first = Array.IndexOf(repeated, "o4");
            string[] withoutFirst = repeated.Where((_, i) => i != first).ToArray();
            Assert.IsFalse(held.MoveTo(withoutFirst, "o4", added: false));
            Assert.AreSame(repeated, held.Ids);
            Assert.IsTrue(held.Holds("o4"));
        }

        [Test]
        public void NeoEnumSet_WritesOptionIds()
        {
            var app = LoadGeneratedClient();
            NeoEnumSet<Element> elements = app.Save.Elements;

            Assert.IsTrue(elements.Add(Element.ice));
            Assert.IsTrue(elements.Add(Element.fire));
            Assert.IsFalse(elements.Add(Element.ice));

            CollectionAssert.AreEqual(new[] { Element.ice, Element.fire }, elements.ToArray());
            string[] stored = JObject.Parse(app.SerializeSaveData())
                .Descendants()
                .OfType<JArray>()
                .Select(array => array.Select(token => token.ToString()).ToArray())
                .Single(array => array.Contains(Element.ice.OptionId()));
            CollectionAssert.AreEqual(new[] { Element.ice.OptionId(), Element.fire.OptionId() }, stored);
            var view = elements.AsReadOnly();
            Assert.IsFalse(view.TryWritable(out _));
            Assert.IsTrue(view.TryGetValue(Element.fire, out var found));
            Assert.AreEqual(Element.fire, found);
            Assert.AreEqual(1, elements.RemoveWhere(item => item == Element.fire));
            Assert.IsFalse(view.TryGetValue(Element.fire, out _));
            Assert.IsTrue(elements.SetEquals(new[] { Element.ice }));
        }

        [Test]
        public void EnumRemoveWhereObservesTheLiveSelectionDuringCallbacks()
        {
            using var app = LoadGeneratedClient();
            var elements = app.Save.Elements;
            elements.UnionWith(new[] { Element.ice, Element.fire });
            var view = elements.AsReadOnly();
            Assert.That(elements.RemoveWhere(_ => view.Count == 2), Is.EqualTo(1));
            Assert.IsTrue(view.SetEquals(new[] { Element.fire }));
            Assert.That(elements.RemoveWhere(item => elements.Remove(item)), Is.Zero);
            Assert.That(view.Count, Is.Zero);
            elements.UnionWith(new[] { Element.ice, Element.fire });
            var client = ((INeoCollectionView)elements).CollectionClient!;
            long before = client.WriteRevision;
            Assert.AreEqual(2, elements.RemoveWhere(_ => view.Count > 0));
            Assert.AreEqual(before + 1, client.WriteRevision);
            Assert.That(view.Count, Is.Zero);
        }

        [Test]
        public void InterfaceSetProperty_AcceptsEverySetImplementer()
        {
            var app = LoadGeneratedClient();
            var owned = new OwnedCrew(Crew: new[] { new Hero(Name: "Ann") }, Tags: new[] { Element.fire });
            app.Save.Allies.Add(new Hero(Name: "Bo"));
            Hero picked = app.Save.Allies.Single();
            var lookup = new PickedCrew(Crew: new[] { new NeoLookupSelection(picked.valueId!) });

            ICrew[] crews = { owned, lookup };
            INeoReadOnlySet<IReadOnlyHero>[] heroes = crews.Select(crew => crew.Crew).ToArray();
            INeoReadOnlySet<Element> tags = ((ICrew)owned).Tags;

            Assert.IsInstanceOf<NeoReadOnlySet<IReadOnlyHero>>(heroes[0]);
            Assert.IsInstanceOf<NeoReadOnlyLookupSet<IReadOnlyHero>>(heroes[1]);
            Assert.IsInstanceOf<NeoReadOnlyEnumSet<Element>>(tags);
            Assert.AreEqual("Ann", heroes[0].Single().Name);
            Assert.IsTrue(heroes[1].Contains(picked));
            Assert.IsFalse(heroes[1].TryWritable(out _));
            Assert.IsTrue(heroes[1].TryGetValue(picked, out var found));
            Assert.AreEqual(picked.valueId, found!.valueId);
            Assert.IsTrue(tags.Contains(Element.fire));
        }

        [Test]
        public void ToSet_KeepsTheFirstOccurrenceInOrderByValue()
        {
            using var script = new Script(BuildProjectData());
            script.scope["xs"] = new object?[] { 3.0, 1.0, 3.0, 0.0, 2.0, -0.0, 1.0 };

            object? result = script.Eval(ToSet("xs", reference: false));

            CollectionAssert.AreEqual(new object?[] { 3.0, 1.0, 0.0, 2.0 }, (System.Collections.IEnumerable)result!);
        }

        [Test]
        public void ToSet_KeepsTheFirstOccurrenceInOrderByIdentity()
        {
            using var script = new Script(BuildProjectData());
            object? ann = script.Eval(Ref("ally-a"));
            object? bo = script.Eval(Ref("ally-b"));
            // Same Name as ally-a, different row.
            object? otherAnn = script.Eval(Ref("box-a"));
            script.scope["xs"] = new[] { ann, bo, ann, otherAnn, bo };

            object? result = script.Eval(ToSet("xs", reference: true));

            CollectionAssert.AreEqual(new[] { ann, bo, otherAnn }, (System.Collections.IEnumerable)result!);
        }

        [Test]
        public void LocalSet_ParameterMutationKeepsAliasesAndReinsertionOrder()
        {
            using var script = new Script(BuildProjectData());
            script.scope["xs"] = new object?[] { 3.0, 1.0, 3.0, 2.0 };
            object set = script.Eval(ToSet("xs", reference: false))!;
            script.scope["set"] = set;
            script.scope["alias"] = set;
            var pointer = new VariablePointer { type = PointerKind.Variable, variableId = "set" };
            var target = new WriteTarget
            {
                pointer = pointer,
                typeInfo = new LookupTypeInfo
                {
                    type = MemberKind.Lookup,
                    required = true,
                    entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true }
                },
                writability = WritabilityKind.Local,
            };
            script.Mutate(target, CollectionMutationKind.Add, Int(1));
            script.Mutate(target, CollectionMutationKind.Add, Int(4));
            script.Mutate(target, CollectionMutationKind.Remove, Int(1));
            Assert.AreEqual(false, script.Eval(Contains(pointer, Int(1), reference: false)));
            script.Mutate(target, CollectionMutationKind.Add, Int(1));
            CollectionAssert.AreEqual(new object?[] { 3.0, 2.0, 4.0, 1.0 }, (System.Collections.IEnumerable)script.scope["alias"]!);
            script.Mutate(target, CollectionMutationKind.Clear);
            CollectionAssert.IsEmpty((System.Collections.IEnumerable)set);
            script.Mutate(target, CollectionMutationKind.Add, Int(7));
            Assert.AreEqual(true, script.Eval(Contains(pointer, Int(7), reference: false)));
            CollectionAssert.AreEqual(new object?[] { 3.0, 1.0, 3.0, 2.0 }, (object?[])script.scope["xs"]!);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StoredSetContainsUsesTheWriteIndexOnlyOutsideCaptures(bool typed)
        {
            using var script = new Script(BuildProjectData());
            var entry = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var target = new WriteTarget
            {
                pointer = Ref(LuckyValueId),
                typeInfo = SetOf(entry),
                writability = WritabilityKind.Save,
            };
            script.Mutate(target, CollectionMutationKind.Add, Int(5));
            var index = NSGetterEvaluator.CachedStoredEquality(script.client, NeoValueOwnership.Save, LuckyValueId)!;
            Assert.IsTrue(script.client.TryGetMember("lucky-member", out var member));
            script.scope["set"] = NSGetterEvaluator.ResolveValueIfId(LuckyValueId, script.ctx, NeoValueOwnership.Save, member);
            var variable = new VariablePointer { type = PointerKind.Variable, variableId = "set" };
            object? Probe(int value)
            {
                var contains = (FunctionPointer)Contains(variable, Int(value), reference: false);
                if (typed)
                    ((ContainsFunction)contains.function).info.equality = new EqualitySite { type = entry };
                return script.Eval(contains);
            }

            Assert.AreEqual(true, Probe(3));
            Assert.AreEqual(3, index.ProbeValue);
            var enclosing = script.client.BeginGetterReadCapture();
            Assert.AreEqual(false, Probe(9));
            var capture = script.client.EndGetterReadCapture(enclosing);
            Assert.AreEqual(3, index.ProbeValue);
            Assert.IsTrue(capture.reads!.Contains(LuckyValueId));
            Assert.IsTrue(capture.reads.Contains("lucky-7"));
            var key = new NeoClient.GetterMemoKey(NeoValueOwnership.Save, LuckyValueId, "has-nine", NeoValueOwnership.Save);
            script.client.MemoizeGetter(key, false, null, capture);
            Assert.IsNotNull(script.client.FindMemoizedGetter(key));

            var edit = new NeoWritePlan(script.client);
            edit.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "lucky-7", value = 9 });
            edit.Commit();
            Assert.IsNull(script.client.FindMemoizedGetter(key));
            Assert.AreEqual(true, Probe(9));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StoredSetSnapshotDoesNotUseTheReplacementsIndex(bool custom)
        {
            var data = BuildProjectData();
            using var script = custom ? ModuloSetScript(data) : new Script(data);
            Assert.IsTrue(script.client.TryGetMember("lucky-member", out var member));
            var reader = new NSGetterEvaluator.Context(script.client, null, null);
            script.scope["before"] = NSGetterEvaluator.ResolveValueIfId(LuckyValueId, reader, NeoValueOwnership.Save, member);
            var target = new WriteTarget
            {
                pointer = Ref(LuckyValueId),
                typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }),
                writability = WritabilityKind.Save,
            };
            script.Mutate(target, CollectionMutationKind.Add, Int(5));
            var index = NSGetterEvaluator.CachedStoredEquality(script.client, NeoValueOwnership.Save, LuckyValueId)!;
            // The receiver has already been evaluated when the argument publishes
            // a write. Reading a variable instead would resolve the new row.
            var old = new ValuePointer { type = PointerKind.Value, primitiveResolved = true, primitive = script.scope["before"] };
            var last = index.ProbeValue;
            Assert.AreEqual(true, NSGetterEvaluator.EvaluatePointer(Contains(old, Int(7), reference: false), script.scope, reader));
            Assert.AreSame(last, index.ProbeValue);

            var live = new VariablePointer { type = PointerKind.Variable, variableId = "before" };
            var enclosing = script.client.BeginGetterReadCapture();
            object? HasFive(Pointer set) =>
                NSGetterEvaluator.EvaluatePointer(Contains(set, Int(5), reference: false), script.scope, reader);
            Assert.AreEqual(false, HasFive(old));
            Assert.AreEqual(true, HasFive(live));
            Assert.AreEqual(custom, NSGetterEvaluator.EvaluatePointer(Contains(old, Int(17), reference: false), script.scope, reader));
            script.client.RecycleGetterCapture(script.client.EndGetterReadCapture(enclosing));
        }

        [Test]
        public void DuplicateAddObservesTheSetWithoutStartingAWrite()
        {
            using var script = new Script(BuildProjectData());
            var target = new WriteTarget
            {
                pointer = Ref(LuckyValueId),
                typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }),
                writability = WritabilityKind.Save,
            };
            script.Mutate(target, CollectionMutationKind.Add, Int(5));
            var client = script.client;
            var index = NSGetterEvaluator.CachedStoredEquality(client, NeoValueOwnership.Save, LuckyValueId);
            Assert.IsNotNull(index);
            client.EnterScriptWrites();
            var previous = client.BeginGetterReadCapture(readsOnly: true, edges: true);
            bool observed;
            try
            {
                script.Mutate(target, CollectionMutationKind.Add, Int(7));
                Assert.AreEqual(7, index!.ProbeValue);
                Assert.IsNull(client.PendingScriptWrites);
            }
            finally
            {
                var capture = client.EndGetterReadCapture(previous);
                client.ExitScriptWrites();
                observed = capture.reads?.Contains(LuckyValueId) == true;
                client.RecycleGetterCapture(capture);
            }
            Assert.IsTrue(observed);
        }

        [Test]
        public void StoredKeyIndexSurvivesAddsAndClearsBeforeTheNextProbe()
        {
            using var script = new Script(BuildProjectData());
            var target = new WriteTarget
            {
                pointer = Ref(LuckyValueId),
                typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }),
                writability = WritabilityKind.Save,
            };
            script.Mutate(target, CollectionMutationKind.Add, Int(5));
            var index = NSGetterEvaluator.CachedStoredEquality(script.client, NeoValueOwnership.Save, LuckyValueId);
            Assert.IsNotNull(index);
            script.Mutate(target, CollectionMutationKind.Add, Int(7));
            Assert.AreSame(index, NSGetterEvaluator.CachedStoredEquality(script.client, NeoValueOwnership.Save, LuckyValueId));
            script.client.EnterScriptWrites();
            try
            {
                script.Mutate(target, CollectionMutationKind.Clear);
                script.Mutate(target, CollectionMutationKind.Add, Int(7));
                Assert.AreEqual(false, script.Eval(Contains(target.pointer, Int(5), reference: false)));
                Assert.AreEqual(true, script.Eval(Contains(target.pointer, Int(7), reference: false)));
            }
            finally
            {
                script.client.ExitScriptWrites();
            }
            CollectionAssert.AreEqual(new double?[] { 7 }, script.Numbers(LuckyValueId));
        }

        [Test]
        public void StoredSet_AddOfAPresentKeyIsANoOpAndRemoveContainsMatchByKey()
        {
            using var script = new Script(BuildProjectData());
            Pointer lucky = Ref(LuckyValueId);
            var target = new WriteTarget
            {
                pointer = lucky,
                typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }),
                writability = WritabilityKind.Save,
            };

            script.Mutate(target, CollectionMutationKind.Add, Int(3));
            CollectionAssert.AreEqual(new[] { "lucky-3", "lucky-7" }, script.EntryIds(LuckyValueId));
            script.Mutate(target, CollectionMutationKind.Add, Int(5));
            CollectionAssert.AreEqual(new double?[] { 3, 7, 5 }, script.Numbers(LuckyValueId));
            Assert.AreEqual(true, script.Eval(Contains(lucky, Int(7), reference: false)));

            script.Mutate(target, CollectionMutationKind.Remove, Int(7));

            CollectionAssert.AreEqual(new double?[] { 3, 5 }, script.Numbers(LuckyValueId));
            Assert.AreEqual(false, script.Eval(Contains(lucky, Int(7), reference: false)));
        }

        /// <summary>
        /// A stored Enum set holds option ids, which a script write commits
        /// without a plan when no batch holds it. It must still notify once
        /// per effective change, write nothing for a present Add or an absent
        /// Remove, and keep its order.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void StoredEnumSet_ScriptWritesNotifyOncePerEffectiveChange(bool held)
        {
            using var script = new Script(BuildEnumSetProjectData());
            var entry = new EnumTypeInfo { type = MemberKind.Enum, enumId = "moods", required = true };
            var target = new WriteTarget
            {
                pointer = Ref("moods"),
                typeInfo = new LookupTypeInfo { type = MemberKind.Lookup, required = true, entryTypeInfo = entry },
                writability = WritabilityKind.Save,
            };
            Pointer Option(string id) => new ValuePointer
            {
                type = PointerKind.Value,
                value = new Value { typeInfo = entry, value = new JArray(id) },
            };
            int notified = 0;
            using var subscription = script.client.SubscribeWritableValue("moods", (_, _) => notified++);
            long revision = script.client.WriteRevision;

            void Run(string mutation, string? option, int expectedNotifications, params string[] expected)
            {
                int before = notified;
                long beforeRevision = script.client.WriteRevision;
                if (held)
                    script.client.EnterScriptWrites();
                try
                {
                    if (option is null)
                        script.Mutate(target, mutation);
                    else
                        script.Mutate(target, mutation, Option(option));
                }
                finally
                {
                    if (held)
                        script.client.ExitScriptWrites();
                }
                Assert.AreEqual(expectedNotifications, notified - before, $"{mutation} {option}");
                if (expectedNotifications == 0)
                    Assert.AreEqual(beforeRevision, script.client.WriteRevision, $"{mutation} {option} writes nothing");
                CollectionAssert.AreEqual(expected, script.EntryIds("moods"), $"{mutation} {option}");
            }

            Run(CollectionMutationKind.Add, "sad", 1, "happy", "sad");
            Run(CollectionMutationKind.Add, "sad", 0, "happy", "sad");
            Run(CollectionMutationKind.Remove, "calm", 0, "happy", "sad");
            Run(CollectionMutationKind.Add, "calm", 1, "happy", "sad", "calm");
            Run(CollectionMutationKind.Remove, "happy", 1, "sad", "calm");
            Run(CollectionMutationKind.Add, "happy", 1, "sad", "calm", "happy");
            Run(CollectionMutationKind.Clear, null, 1);
            Assert.AreEqual(false, script.Eval(Contains(Ref("moods"), Option("sad"), reference: false)));
            Assert.Greater(script.client.WriteRevision, revision);
        }

        /// <summary>
        /// A stored Enum set's direct writes match its held batch's: the same
        /// entries, notifications and errors for an unknown option, a Clear
        /// of an empty set, and reads between writes.
        /// </summary>
        [Test]
        public void StoredEnumSet_DirectWritesMatchHeldWrites()
        {
            string Outcomes(bool held)
            {
                using var script = new Script(BuildEnumSetProjectData());
                var entry = new EnumTypeInfo { type = MemberKind.Enum, enumId = "moods", required = true };
                var target = new WriteTarget
                {
                    pointer = Ref("moods"),
                    typeInfo = new LookupTypeInfo { type = MemberKind.Lookup, required = true, entryTypeInfo = entry },
                    writability = WritabilityKind.Save,
                };
                Pointer Option(string id) => new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value { typeInfo = entry, value = new JArray(id) },
                };
                int notified = 0;
                using var subscription = script.client.SubscribeWritableValue("moods", (_, _) => notified++);
                var log = new System.Text.StringBuilder();

                void Run(string mutation, string? option)
                {
                    int before = notified;
                    long revision = script.client.WriteRevision;
                    // A warm read before each write keeps the cached row in play.
                    bool sad = (bool)script.Eval(Contains(Ref("moods"), Option("sad"), reference: false))!;
                    string error = "";
                    if (held)
                        script.client.EnterScriptWrites();
                    try
                    {
                        if (option is null)
                            script.Mutate(target, mutation);
                        else
                            script.Mutate(target, mutation, Option(option));
                    }
                    catch (Exception e)
                    {
                        error = e.GetType().Name;
                    }
                    finally
                    {
                        if (held)
                            script.client.ExitScriptWrites();
                    }
                    bool sadAfter = (bool)script.Eval(Contains(Ref("moods"), Option("sad"), reference: false))!;
                    log.Append($"{mutation} {option}: {string.Join(",", script.EntryIds("moods"))} notified={notified - before} "
                        + $"wrote={script.client.WriteRevision != revision} sad={sad}/{sadAfter} error={error}\n");
                }

                Run(CollectionMutationKind.Clear, null);
                Run(CollectionMutationKind.Clear, null);
                Run(CollectionMutationKind.Remove, "sad");
                Run(CollectionMutationKind.Add, "sad");
                Run(CollectionMutationKind.Add, "angry");
                Run(CollectionMutationKind.Add, "happy");
                Run(CollectionMutationKind.Remove, "sad");
                Run(CollectionMutationKind.Add, "sad");
                return log.ToString();
            }

            Assert.AreEqual(Outcomes(held: true), Outcomes(held: false));
        }

        /// <summary><see cref="BuildProjectData"/> with a Save Enum set, Moods, holding happy.</summary>
        private static ProjectData BuildEnumSetProjectData()
        {
            ProjectData data = BuildProjectData();
            data.enums["moods"] = new NeoCompose.Runtime.Json.Enum
            {
                id = "moods",
                projectId = "project-sets",
                name = "Moods",
                options = new Dictionary<string, EnumOption>
                {
                    ["happy"] = new EnumOption { text = "Happy" },
                    ["sad"] = new EnumOption { text = "Sad" },
                    ["calm"] = new EnumOption { text = "Calm" },
                },
                optionKeyOrder = new List<string> { "happy", "sad", "calm" },
            };
            data.members["moods-member"] = new EnumMember
            {
                id = "moods-member",
                name = "Moods",
                kind = MemberKind.Enum,
                enumId = "moods",
                Selection = NeoMemberSelectionKind.Multi,
                Requirement = NeoMemberRequirementKind.Required,
                projectId = "project-sets",
            };
            ((ObjectMemberValue)data.values["root-save-value"]).value!["Moods"] = "moods";
            data.values["moods"] = new ArrayMemberValue { id = "moods", value = new[] { "happy" } };
            data.classes["save-root-class"].schema["Moods"] = "moods-member";
            return data;
        }

        /// <summary>
        /// Within one execution the Set's pending entries answer Add, Remove,
        /// and Contains by key without committing the batch.
        /// </summary>
        [Test]
        public void PendingSet_MatchesByKeyAcrossOneExecution()
        {
            using var script = new Script(BuildProjectData());
            Pointer lucky = Ref(LuckyValueId);
            var target = new WriteTarget
            {
                pointer = lucky,
                typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }),
                writability = WritabilityKind.Save,
            };

            script.client.EnterScriptWrites();
            try
            {
                script.Mutate(target, CollectionMutationKind.Add, Int(5));
                Assert.AreEqual(true, script.Eval(Contains(lucky, Int(5), reference: false)));
                script.Mutate(target, CollectionMutationKind.Add, Int(5));
                script.Mutate(target, CollectionMutationKind.Remove, Int(3));
                Assert.AreEqual(false, script.Eval(Contains(lucky, Int(3), reference: false)));
                script.Mutate(target, CollectionMutationKind.Add, Int(3));
                Assert.AreEqual(true, script.Eval(Contains(lucky, Int(3), reference: false)));
            }
            finally
            {
                script.client.ExitScriptWrites();
            }

            CollectionAssert.AreEqual(new double?[] { 7, 5, 3 }, script.Numbers(LuckyValueId));
        }

        [Test]
        public void PendingSetUsesTheFieldsStoreForReadsAndRepeatedWrites()
        {
            var data = BuildProjectData();
            data.members["lucky-member"].Storage = NeoMemberStorage.Session;
            using var script = new Script(data);
            var lucky = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                memberId = "lucky-member",
                keyOf = new KeyOf
                {
                    pointer = Ref("root-save-value"),
                    key = new ValuePointer { type = PointerKind.Value, primitiveResolved = true, primitive = "Lucky" },
                },
            };
            var target = new WriteTarget
            {
                pointer = lucky,
                typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }),
                writability = WritabilityKind.Session,
            };
            var client = script.client;
            var revision = client.WriteRevision;
            client.EnterScriptWrites();
            try
            {
                script.Mutate(target, CollectionMutationKind.Add, Int(5));
                var pending = client.PendingScriptWrites?.Collection(NeoValueOwnership.Session, LuckyValueId);
                Assert.That(pending, Is.Not.Null);
                Assert.That(script.Eval(Contains(lucky, Int(5), reference: false)), Is.True);
                script.Mutate(target, CollectionMutationKind.Add, Int(9));
                Assert.That(client.PendingScriptWrites?.Collection(NeoValueOwnership.Session, LuckyValueId), Is.SameAs(pending));
                Assert.That(client.WriteRevision, Is.EqualTo(revision));
            }
            finally
            {
                client.ExitScriptWrites();
            }
            CollectionAssert.AreEqual(new double?[] { 3, 7, 5, 9 }, script.Numbers(LuckyValueId));
        }

        /// <summary>
        /// P108 §6. Repeated <c>Contains</c> on a stored value Set reads each
        /// entry row once per getter capture, and a new capture reads again.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void StoredSetContains_ReadsEachEntryOncePerCapture(bool noNode)
        {
            using var script = new Script(BuildProjectData());
            Pointer lucky = Ref(LuckyValueId);
            if (noNode)
            {
                Assert.IsTrue(script.client.TryGetMember("lucky-member", out var member));
                Assert.IsTrue(script.client.TryGetValue(LuckyValueId, out ArrayMemberValue? row));
                script.scope["set"] = NSGetterEvaluator.UnwrapRow(row!, script.ctx, NeoValueOwnership.Save, member!);
                lucky = new VariablePointer { type = PointerKind.Variable, variableId = "set" };
            }
            int ReadsOf(NeoClient.GetterCaptureFrame capture, string id)
            {
                int reads = 0;
                for (int i = 0; i < capture.valueReads!.Count; i++)
                {
                    if (capture.valueReads.items[i] == id)
                        reads++;
                }
                return reads;
            }

            using (script.client.CaptureValueReads(new HashSet<string>()))
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    var enclosing = script.client.BeginGetterReadCapture();
                    Assert.AreEqual(true, script.Eval(Contains(lucky, Int(3), reference: false)));
                    Assert.AreEqual(true, script.Eval(Contains(lucky, Int(7), reference: false)));
                    Assert.AreEqual(false, script.Eval(Contains(lucky, Int(9), reference: false)));
                    var capture = script.client.EndGetterReadCapture(enclosing);
                    Assert.AreEqual(1, ReadsOf(capture, "lucky-3"), $"pass {pass}");
                    Assert.AreEqual(1, ReadsOf(capture, "lucky-7"), $"pass {pass}");
                    script.client.RecycleGetterCapture(capture);
                }
            }
        }

        private static NeoCollectionComparer StoredComparer(ProjectData data, string type, string equals, string hash)
        {
            var exported = NeoTestExport.Read(System.IO.File.ReadAllText("Packages/com.ryanbliss.neocompose/Tests/p127-equality-parity-export.json"));
            string interfaceId = NeoPrimitiveConformance.InterfaceId("IEqualityComparer`1");
            var declaration = exported.interfaces[interfaceId];
            data.interfaces[interfaceId] = declaration;
            const string classId = "stored-comparer-class";
            foreach (string id in new[] { equals, hash })
            {
                data.classes["save-root-class"].schema.Remove(id);
                var member = (FunctionMember)data.members[id];
                member.name = id == equals ? "Equals" : "GetHashCode";
                member.Modifier = NeoMemberModifierKind.Sealed;
            }
            data.classes[classId] = new NeoSchemaClass
            {
                id = classId,
                name = "StoredComparer",
                schema = new() { ["Equals"] = equals, ["GetHashCode"] = hash },
                implementsInterfaces = new List<InterfaceConstruction>
                {
                    new() { interfaceId = interfaceId, arguments = new() { [declaration.genericParams![0].id] = TestTypeBindings.FromKey(type) } },
                },
            };
            data.values["stored-comparer"] = new ObjectMemberValue { id = "stored-comparer", classId = classId, value = new() };
            return new NeoCollectionComparer { kind = NeoCollectionComparerKind.Value, valueId = "stored-comparer" };
        }

        [Test]
        public void StoredDictionaryComparerIsSharedByHostAndEvaluator()
        {
            var data = BuildProjectData();
            foreach (var (id, result, arity) in new[] { ("dict-eq", MemberKind.Bool, 2), ("dict-hash", MemberKind.Int, 1) })
            {
                data.members[id] = new FunctionMember
                {
                    id = id,
                    name = id,
                    kind = MemberKind.Function,
                    Modifier = NeoMemberModifierKind.Static,
                    returnTypeInfo = new PrimitiveTypeInfo { type = result, required = true },
                    argumentTypes = Enumerable.Range(0, arity).Select(n => new FunctionArgumentTypeInfo { name = "p" + n, type = MemberKind.String, required = true }).ToArray(),
                };
                data.classes["save-root-class"].schema[id] = id;
            }
            data.members["words-member"] = new DictionaryMember
            {
                id = "words-member",
                name = "Words",
                kind = MemberKind.Dictionary,
                entryMemberId = "lucky-entry",
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.classes["save-root-class"].schema["Words"] = "words-member";
            ((ObjectMemberValue)data.values["root-save-value"]).value!["Words"] = "words";
            var comparer = StoredComparer(data, "string", "dict-eq", "dict-hash");
            data.values["words"] = new ObjectMemberValue
            {
                id = "words",
                value = new() { ["A"] = "word-a" },
                comparer = comparer,
            };
            data.values["word-a"] = new NumberMemberValue { id = "word-a", value = 1 };
            using var script = new Script(data);
            int hashes = 0;
            script.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["dict-eq"] = (_, _, args, _) => StringComparer.OrdinalIgnoreCase.Equals((string?)args[0], (string?)args[1]),
                ["dict-hash"] = (_, _, args, _) => { hashes++; return StringComparer.OrdinalIgnoreCase.GetHashCode((string)args[0]!); },
            });
            using var node = new NeoMemberDictionaryWritable(script.client, "words-member", "words", NeoValueOwnership.Save);
            var host = new NeoDictionary<int>(script.client, node,
                (_, entry) => Convert.ToInt32(((NumberMemberValue)entry.value!).value), value => NeoValueWritePayload.FromValue(value));
            Assert.That(host.ContainsKey("a"), Is.True);
            Assert.That(hashes, Is.EqualTo(2));
            hashes = 0;
            var read = new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf
                {
                    pointer = Ref("words"),
                    key = new ValuePointer { type = PointerKind.Value, primitiveResolved = true, primitive = "a" },
                }
            };
            Assert.That(script.Eval(read), Is.EqualTo(1d));
            Assert.That(hashes, Is.EqualTo(1), "the evaluator shares the host's warm index");
            var held = host.Comparer;
            Assert.That(held.Equals("a", "A"), Is.True);
            hashes = 0;
            host.Add("B", 2);
            host.Add("C", 3);
            Assert.That(hashes, Is.EqualTo(2));
            Assert.That(host.Comparer, Is.SameAs(held));
            hashes = 0;
            host["b"] = 5;
            Assert.That(hashes, Is.EqualTo(1));
            Assert.That(host.Keys, Does.Contain("B").And.Not.Contain("b"));
            Assert.That(host["B"], Is.EqualTo(5));
            hashes = 0;
            Assert.Throws<ArgumentException>(() => host.Add("b", 6));
            Assert.That(hashes, Is.EqualTo(1));
            hashes = 0;
            Assert.That(host.Remove("b"), Is.True);
            Assert.That(hashes, Is.EqualTo(1));
            var edit = new NeoWritePlan(script.client);
            edit.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "word-a", value = 9 });
            edit.Commit();
            hashes = 0;
            Assert.That(host.ContainsKey("a"), Is.True);
            Assert.That(hashes, Is.EqualTo(1), "dictionary value writes do not rebuild key hashes");
            Assert.That(host["a"], Is.EqualTo(9));
            hashes = 0;
            host.Clear();
            Assert.That(host.Count, Is.Zero);
            Assert.That(hashes, Is.Zero);
        }

        private sealed class Money : NeoGeneratedClassValue
        {
            private readonly NeoMemberClass held;
            internal Money(NeoClient client, NeoMemberClass node, bool readOnly) : base(client, node, ItemClassId, readOnly) => held = node;
            internal int Amount
            {
                get => NeoGeneratedTypesSupport.ReadInt(held.Get<NeoMemberInt>("Amount"))!.Value;
                set => NeoGeneratedTypesSupport.SetValue(NeoGeneratedTypesSupport.AsWritable(held), "Amount", NeoValueWritePayload.FromInt(value));
            }
        }

        [Test]
        public void NullableClassSetDistinguishesAStoredNullFromAMiss()
        {
            var data = BuildProjectData();
            data.members["ally-entry"].Requirement = NeoMemberRequirementKind.Optional;
            using var script = new Script(data);
            var node = script.client.save.Get<NeoMemberListWritable>("Allies");
            var set = new NeoSet<Money?>(script.client, node,
                (client, child) => ((NeoMemberClass)child).value?.value is null
                    ? null : new Money(client, (NeoMemberClass)child, true),
                item => NeoGeneratedTypesSupport.ValueReference(item));
            Assert.IsFalse(set.TryGetValue(null, out _));
            Assert.IsTrue(set.Add(null));
            Assert.IsFalse(set.Add(null));
            Assert.IsTrue(set.TryGetValue(null, out var stored));
            Assert.IsNull(stored);
            Assert.IsTrue(set.Remove(null));
            Assert.IsFalse(set.Contains(null));
        }

        private static Script MoneySet(out NeoSet<Money> host)
        {
            var data = BuildProjectData();
            data.classes[ItemClassId].name = "Money";
            data.classes[ItemClassId].schema = new()
            {
                ["Amount"] = "item-amount"
            };
            data.members["item-amount"] = new IntMember { id = "item-amount", name = "Amount", kind = MemberKind.Int, Requirement = NeoMemberRequirementKind.Required };
            foreach (var (id, amount) in new[] { ("ally-a", 1), ("ally-b", 2), ("probe", 7) })
            {
                data.values[id] = Object(id, ItemClassId, new()
                {
                    ["Amount"] = id + "-amount"
                });
                data.values[id + "-amount"] = new NumberMemberValue { id = id + "-amount", value = amount };
            }
            foreach (var (id, kind, arity) in new[] { ("money-equals", MemberKind.Bool, 2), ("money-hash", MemberKind.Int, 1) })
                data.members[id] = new FunctionMember
                {
                    id = id,
                    name = id,
                    kind = MemberKind.Function,
                    returnTypeInfo = new PrimitiveTypeInfo { type = kind, required = true },
                    argumentTypes = Enumerable.Range(0, arity).Select(i => new FunctionArgumentTypeInfo { name = "p" + i, type = MemberKind.Class, required = true, classId = ItemClassId }).ToArray()
                };
            data.values[AlliesValueId].comparer = StoredComparer(data, "c:" + ItemClassId, "money-equals", "money-hash");
            var script = new Script(data);
            script.client.RegisterGeneratedClassFactories(new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                [ItemClassId] = (client, node) => new Money(client, node, true),
            }, new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
            {
                [ItemClassId] = (client, node) => new Money(client, node, false),
            });
            Money Value(object? value) => (Money)script.client.ResolveRegisteredGeneratedClassValue(NeoGeneratedTypesSupport.ValueId(value)!, NeoValueOwnership.Save)!;
            script.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["money-equals"] = (_, _, args, _) => Value(args[0]).Amount == Value(args[1]).Amount,
                ["money-hash"] = (_, _, args, _) => Value(args[0]).Amount,
            });
            var node = script.client.save.Get<NeoMemberListWritable>("Allies");
            host = new NeoSet<Money>(script.client, node,
                (client, entry) => NeoGeneratedTypesSupport.ResolveInterfaceValue<Money>(client, (NeoMemberClass)entry, false)!,
                money => NeoGeneratedTypesSupport.ValueReference(money));
            return script;
        }

        [Test]
        public void RemoveWhereReindexesAnEditedFieldWithoutReplacingTheEntry()
        {
            using var script = MoneySet(out var host);
            var first = host.First();
            int removed = host.RemoveWhere(item =>
            {
                if (item.valueId == first.valueId)
                    Assert.IsTrue(host.Remove(item));
                else
                    item.Amount = 7;
                return true;
            });
            Assert.AreEqual(1, removed);
            Assert.IsEmpty(host);
        }

        [Test]
        public void MoneyFieldMutationInvalidatesTheSharedStoredSetIndex()
        {
            using var script = MoneySet(out var host);
            var probe = (Money)script.client.ResolveRegisteredGeneratedClassValue("probe", NeoValueOwnership.Save)!;
            Assert.That(host.Contains(probe), Is.False);
            var first = host.First();
            int original = first.Amount;
            var replayInputs = new HashSet<string>();
            using (script.client.CaptureValueReads(replayInputs))
                Assert.AreEqual(original, first.Amount);
            Assert.IsFalse(replayInputs.Contains(first.valueId + "-amount"),
                "Reading a held field outside the comparer must not add a constructor dependency.");
            first.Amount = 7;
            Assert.IsTrue(host.TryGetValue(probe, out var stored));
            Assert.AreEqual(first.valueId, stored!.valueId);
            Assert.AreNotEqual(probe.valueId, stored.valueId);
            Assert.That(host.Contains(probe), Is.True, "C# must rebuild after a held entry field changes.");
            var search = (ContainsFunction)((FunctionPointer)Contains(Ref(AlliesValueId), Ref("probe"), false)).function;
            search.info.equality = new EqualitySite { type = ItemType };
            Assert.That(script.Eval(new FunctionPointer { type = PointerKind.Function, function = search }), Is.True, "NeoScript sees the same new key.");
        }

        private static Script ModuloSetScript(ProjectData data, Action? onHash = null)
        {
            foreach (var (id, result, arity) in new[] { ("b6-eq", MemberKind.Bool, 2), ("b6-hash", MemberKind.Int, 1) })
                data.members[id] = new FunctionMember
                {
                    id = id,
                    name = id,
                    kind = MemberKind.Function,
                    Modifier = NeoMemberModifierKind.Static,
                    returnTypeInfo = new PrimitiveTypeInfo { type = result, required = true },
                    argumentTypes = Enumerable.Range(0, arity).Select(n => new FunctionArgumentTypeInfo { name = "p" + n, type = MemberKind.Int, required = true }).ToArray(),
                };
            data.classes["save-root-class"].schema["b6-eq"] = "b6-eq";
            data.classes["save-root-class"].schema["b6-hash"] = "b6-hash";
            data.values[LuckyValueId].comparer = StoredComparer(data, "int", "b6-eq", "b6-hash");
            var script = new Script(data);
            script.client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["b6-eq"] = (_, _, args, _) => Convert.ToDouble(args[0]) % 10 == Convert.ToDouble(args[1]) % 10,
                ["b6-hash"] = (_, _, args, _) =>
                {
                    onHash?.Invoke();
                    return Convert.ToDouble(args[0]) % 10;
                },
            });
            return script;
        }

        [Test]
        public void AStaticReadWhileHashingAnAddedEntryDoesNotDropItsBucket()
        {
            var data = BuildProjectData();
            data.members["counter"] = new IntMember
            {
                id = "counter",
                name = "Counter",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Session,
                Modifier = NeoMemberModifierKind.Static,
                Requirement = NeoMemberRequirementKind.Required,
                valueId = "counter-row",
            };
            data.classes["save-root-class"].schema["Counter"] = "counter";
            data.values["counter-row"] = new NumberMemberValue { id = "counter-row", value = 0 };
            var pointer = new StaticMemberPointer { type = PointerKind.StaticMember, memberId = "counter" };
            int hashes = 0;
            Action? read = null;
            using var script = ModuloSetScript(data, () =>
            {
                hashes++;
                read?.Invoke();
            });
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            Assert.IsTrue(host.Contains(3));
            read = () => script.Eval(pointer);
            Assert.IsTrue(host.Add(5));
            // Binding signals never fire on this index. Retaining one would
            // keep a read set alive for every entry that hashed the counter.
            string signal = script.client.StaticReadKey("counter", NeoValueOwnership.Session);
            Assert.IsFalse(script.client.Comparers!.EqualityReaders.ContainsKey(signal));
            var counter = NeoGeneratedTypesSupport.StaticBinding(script.client, "counter", NeoValueOwnership.Session);
            counter.SetValue(NeoGeneratedTypesSupport.Value(1));
            hashes = 0;
            Assert.IsTrue(host.Contains(15));
            Assert.AreEqual(1, hashes);
        }

        [Test]
        public void RemoveWhereAllowsAWriteToTheSurvivingRow()
        {
            using var script = ModuloSetScript(BuildProjectData());
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            int removed = host.RemoveWhere(item =>
            {
                if (item == 3)
                    return true;
                var plan = new NeoWritePlan(script.client);
                plan.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "lucky-7", value = 8 });
                plan.Commit();
                return false;
            });
            Assert.AreEqual(1, removed);
            CollectionAssert.AreEqual(new[] { 8 }, host);
            Assert.IsTrue(host.Contains(18));
            Assert.IsFalse(host.Contains(17));
        }

        [Test]
        public void RemoveWhereDoesNotReviveAStaleSurvivorWrite()
        {
            var data = BuildProjectData();
            data.values["tally"] = new NumberMemberValue { id = "tally", value = 0 };
            using var script = ModuloSetScript(data);
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            host.RemoveWhere(item =>
            {
                if (item == 3)
                    return true;
                var stale = new NeoWritePlan(script.client);
                var intervening = new NeoWritePlan(script.client);
                intervening.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "tally", value = 1 });
                intervening.Commit();
                stale.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "lucky-7", value = 8 });
                var error = Assert.Throws<InvalidOperationException>(() => stale.Commit());
                StringAssert.Contains("data graph changed", error!.Message);
                return false;
            });
            CollectionAssert.AreEqual(new[] { 7 }, host);
        }

        [Test]
        public void RemoveWhereKeepsItsComparerIndexAcrossUnrelatedWrites()
        {
            int hashes = 0;
            var data = BuildProjectData();
            data.values["tally"] = new NumberMemberValue { id = "tally", value = 0 };
            var ids = new string[32];
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i] = $"lucky-{i}";
                data.values[id] = new NumberMemberValue { id = id, value = i };
            }
            ((ArrayMemberValue)data.values[LuckyValueId]).value = ids;
            using var script = ModuloSetScript(data, () => hashes++);
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            long before = script.client.WriteRevision;
            int tally = 0;
            int removed = host.RemoveWhere(_ =>
            {
                var plan = new NeoWritePlan(script.client);
                plan.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "tally", value = ++tally });
                plan.Commit();
                return true;
            });
            Assert.AreEqual(ids.Length, removed);
            Assert.IsEmpty(host);
            Assert.LessOrEqual(hashes, 5 * ids.Length);
            Assert.AreEqual(before + ids.Length + 1, script.client.WriteRevision, "One tally write per predicate and one set write.");
        }

        [TestCase("ExceptWith", false, false)]
        [TestCase("SymmetricExceptWith", false, false)]
        [TestCase("ExceptWith", true, false)]
        [TestCase("ExceptWith", true, true)]
        [TestCase("SymmetricExceptWith", true, false)]
        [TestCase("SymmetricExceptWith", true, true)]
        public void SetDifferenceProbesOnlyTheArgumentAgainstAWarmIndex(string operation, bool generated, bool mixed)
        {
            int hashes = 0;
            var data = BuildProjectData();
            var ids = new string[128];
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i] = $"lucky-{i}";
                data.values[id] = new NumberMemberValue { id = id, value = mixed && i == 0 ? 1 : i * 10 };
            }
            ((ArrayMemberValue)data.values[LuckyValueId]).value = ids;
            using var script = ModuloSetScript(data, () => hashes++);
            var entry = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var target = new WriteTarget { pointer = Ref(LuckyValueId), typeInfo = SetOf(entry), writability = WritabilityKind.Save };
            var single = new ListLiteralPointer
            {
                type = PointerKind.ListLiteral,
                typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = entry },
                entries = new[] { Int(5) },
            };
            object? Apply(string op) => script.Eval(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CollectionBuiltinFunction
                {
                    type = FunctionKind.CollectionBuiltin,
                    info = new FunctionCollectionBuiltinInfo { op = op, target = target, args = new Pointer[] { single } },
                },
            });

            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            Assert.IsFalse(generated ? host.Contains(5) : (bool)Apply("Overlaps")!);
            Assert.GreaterOrEqual(hashes, ids.Length);
            hashes = 0;
            if (!generated)
                Apply(operation);
            else
            {
                int[] other = mixed ? new[] { 1, 5 } : new[] { 5 };
                if (operation == "ExceptWith")
                    host.ExceptWith(other);
                else
                    host.SymmetricExceptWith(other);
            }
            Assert.LessOrEqual(hashes, mixed ? 8 : 5, "A difference must not hash the entire receiver again.");
            int expected = ids.Length - (mixed ? 1 : 0);
            if (operation == "SymmetricExceptWith")
                expected++;
            Assert.AreEqual(expected, script.EntryIds(LuckyValueId).Length);
            if (mixed)
            {
                hashes = 0;
                Assert.IsTrue(host.Contains(10));
                Assert.IsFalse(host.Contains(1));
                Assert.AreEqual(operation == "SymmetricExceptWith", host.Contains(5));
                Assert.AreEqual(3, hashes, "Survivors retain their cached hashes after a batch.");
            }
        }

        [TestCase("IntersectWith")]
        [TestCase("ExceptWith")]
        [TestCase("SymmetricExceptWith")]
        public void StoredSetRelationsAndDifferencesUseDistinctComparerKeys(string operation)
        {
            var data = BuildProjectData();
            ((NumberMemberValue)data.values["lucky-3"]).value = 1;
            ((NumberMemberValue)data.values["lucky-7"]).value = 11;
            using var script = ModuloSetScript(data);
            var entry = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            var target = new WriteTarget { pointer = Ref(LuckyValueId), typeInfo = SetOf(entry), writability = WritabilityKind.Save };
            Pointer Items(params int[] values) => new ListLiteralPointer
            {
                type = PointerKind.ListLiteral,
                typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = entry },
                entries = values.Select(Int).ToArray(),
            };
            object? Apply(string op, Pointer other) => script.Eval(new FunctionPointer
            {
                type = PointerKind.Function,
                function = new CollectionBuiltinFunction
                {
                    type = FunctionKind.CollectionBuiltin,
                    info = new FunctionCollectionBuiltinInfo { op = op, target = target, args = new[] { other } },
                },
            });

            Assert.That(Apply("SetEquals", Ref(LuckyValueId)), Is.True);
            Assert.That(Apply("SetEquals", Items(21)), Is.True);
            Assert.That(Apply("SetEquals", Items(21, 2)), Is.False);
            Assert.That(Apply("IsSubsetOf", Items(21)), Is.True);
            Assert.That(Apply("IsSubsetOf", Items(2)), Is.False);
            Assert.That(Apply("IsProperSubsetOf", Items(21, 31)), Is.False);
            Assert.That(Apply("IsProperSubsetOf", Items(21, 2)), Is.True);
            Assert.That(Apply("IsSupersetOf", Items(21, 31)), Is.True);
            Assert.That(Apply("IsSupersetOf", Items(21, 2)), Is.False);
            Assert.That(Apply("IsProperSupersetOf", Items()), Is.True);
            Assert.That(Apply("IsProperSupersetOf", Items(21)), Is.False);
            Assert.That(Apply("Overlaps", Items(2, 21)), Is.True);
            Assert.That(Apply("Overlaps", Items(2)), Is.False);
            Apply("IntersectWith", Items(21));
            CollectionAssert.AreEqual(new double?[] { 1, 11 }, script.Numbers(LuckyValueId));
            Apply(operation, operation == "IntersectWith" ? Items() : Items(21, 31));
            Assert.That(script.EntryIds(LuckyValueId), Is.Empty);
        }

        [TestCase("ExceptWith")]
        [TestCase("SymmetricExceptWith")]
        public void GeneratedSetDifferenceDropsAllEquivalentStoredRows(string operation)
        {
            var data = BuildProjectData();
            ((NumberMemberValue)data.values["lucky-3"]).value = 1;
            ((NumberMemberValue)data.values["lucky-7"]).value = 11;
            using var script = ModuloSetScript(data);
            using var node = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, node,
                (_, child) => Convert.ToInt32(((NumberMemberValue)child.value!).value), value => NeoValueWritePayload.FromValue(value));
            if (operation == "ExceptWith")
                host.ExceptWith(new[] { 21, 31 });
            else
                host.SymmetricExceptWith(new[] { 21, 31 });
            Assert.That(host.Count, Is.Zero);
        }

        [Test]
        public void StoredComparerIndexSurvivesCommittedAddsAndRemoves()
        {
            int hashes = 0;
            using var script = ModuloSetScript(BuildProjectData(), () => hashes++);
            var target = new WriteTarget { pointer = Ref(LuckyValueId), typeInfo = SetOf(new PrimitiveTypeInfo { type = MemberKind.Int, required = true }), writability = WritabilityKind.Save };
            var comparerPointer = new CollectionComparerPointer { type = PointerKind.CollectionComparer, op = "Comparer", collection = Ref(LuckyValueId) };
            object originalComparer = script.Eval(comparerPointer)!;
            Assert.That(script.Eval(comparerPointer), Is.SameAs(originalComparer));
            script.Mutate(target, CollectionMutationKind.Add, Int(5));
            Assert.That(script.Eval(comparerPointer), Is.SameAs(originalComparer), "a mutation preserves comparer identity");
            Assert.That(hashes, Is.EqualTo(3), "two initial entries and the argument");
            hashes = 0;
            script.Mutate(target, CollectionMutationKind.Add, Int(9));
            Assert.That(hashes, Is.EqualTo(1), "a committed add retains prior hashes");
            hashes = 0;
            script.Mutate(target, CollectionMutationKind.Remove, Int(7));
            Assert.That(hashes, Is.EqualTo(1));
            CollectionAssert.AreEqual(new double?[] { 3, 5, 9 }, script.Numbers(LuckyValueId));
            var search = (ContainsFunction)((FunctionPointer)Contains(Ref(LuckyValueId), Int(13), false)).function;
            search.info.equality = new EqualitySite { type = new PrimitiveTypeInfo { type = MemberKind.Int, required = true } };
            var searchPointer = new FunctionPointer { type = PointerKind.Function, function = search };
            Assert.That(script.Eval(searchPointer), Is.True, "Set.Contains uses its comparer");
            search.info.equality.comparer = new ValuePointer { type = PointerKind.Value, primitiveResolved = true, primitive = null };
            Assert.That(script.Eval(searchPointer), Is.False, "an explicit null sequence comparer uses default equality");
            search.info.equality.comparer = null;
            var write = new NeoWritePlan(script.client);
            var checkpoint = write.Open();
            write.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "lucky-3", value = 4 });
            using (script.client.ReadCandidate(write))
                Assert.That(script.Eval(searchPointer), Is.False, "entry writes invalidate before publication");
            write.Rollback(checkpoint);
            Assert.That(script.Eval(searchPointer), Is.True, "a rejected write cannot retain candidate hashes");
            using var hostNode = new NeoMemberListWritable(script.client, "lucky-member", LuckyValueId, NeoValueOwnership.Save);
            var host = new NeoSet<int>(script.client, hostNode,
                (_, node) => Convert.ToInt32(((NumberMemberValue)node.value!).value), value => NeoValueWritePayload.FromValue(value));
            var hostComparer = host.Comparer;
            Assert.That(hostComparer.Equals(1, 11), Is.True);
            var view = host.AsReadOnly();
            Assert.IsTrue(view.TryGetValue(13, out int found));
            Assert.AreEqual(3, found);
            Assert.IsFalse(view.TryGetValue(12, out int missing));
            Assert.AreEqual(0, missing);
            hashes = 0;
            Assert.That(host.Contains(13), Is.True);
            Assert.That(hashes, Is.EqualTo(1), "game C# shares the evaluator's warm index");
            hashes = 0;
            for (int probe = 0; probe < 100; probe++)
                Assert.That(host.Contains(13), Is.True);
            Assert.That(hashes, Is.EqualTo(100), "unchanged C# lookups hash only their argument");
            hashes = 0;
            Assert.That(host.Add(15), Is.False);
            Assert.That(hashes, Is.EqualTo(1));
            hashes = 0;
            Assert.That(host.Add(1), Is.True);
            Assert.That(host.Add(2), Is.True);
            Assert.That(hashes, Is.EqualTo(2), "game C# additions retain cached hashes");
            Assert.That(host.Comparer, Is.SameAs(hostComparer));
            hashes = 0;
            Assert.That(host.Remove(12), Is.True);
            Assert.That(hashes, Is.EqualTo(1));
            var edit = new NeoWritePlan(script.client);
            edit.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "lucky-3", value = 4 });
            edit.Commit();
            hashes = 0;
            Assert.That(host.Contains(14), Is.True);
            Assert.That(hashes, Is.EqualTo(host.Count + 1), "entry edits rebuild before game C# lookup");
            Assert.That(script.Eval(searchPointer), Is.False, "NeoScript reads the same edited index");
            Assert.That(host.SetEquals(new[] { 14, 15, 19, 11, 21 }), Is.True);
            Assert.That(host.IsSubsetOf(new[] { 14, 15, 19, 11, 12 }), Is.True);
            Assert.That(host.IsProperSubsetOf(new[] { 14, 15, 19, 11, 12 }), Is.True);
            Assert.That(host.IsSupersetOf(new[] { 14, 24 }), Is.True);
            Assert.That(host.IsProperSupersetOf(new[] { 14, 24 }), Is.True);
            Assert.That(host.Overlaps(new[] { 18, 24 }), Is.True);
            host.ExceptWith(new[] { 14 });
            Assert.That(host.Contains(4), Is.False);
            host.UnionWith(new[] { 18, 28 });
            host.IntersectWith(new[] { 18, 11 });
            Assert.That(host.SetEquals(new[] { 8, 1 }), Is.True);
            host.SymmetricExceptWith(new[] { 18, 28, 17, 27 });
            Assert.That(host.SetEquals(new[] { 1, 7 }), Is.True);
            host.UnionWith(host);
            host.ExceptWith(host);
            Assert.That(host.Count, Is.Zero);
            hashes = 0;
            for (int item = 0; item < 100; item++)
                host.Add(item);
            Assert.That(hashes, Is.EqualTo(100), "each C# Add hashes once, including duplicates");
            Assert.That(host.Count, Is.EqualTo(10));


        }

        /// <summary>
        /// Stored dedupe follows the closed entry member, not the IR's static
        /// <c>reference</c> flag: a T bound to a Class compares by identity
        /// whether or not T is constrained.
        /// </summary>
        [Test]
        public void GenericSet_BoundToAClassComparesByIdentity([Values(false, true)] bool constrained)
        {
            ProjectData data = BuildProjectData();
            if (constrained)
            {
                data.classes[BoxClassId].genericParams![0].constraints = new List<GenericParamConstraint>
                {
                    new()
                    {
                        kind = NeoGenericParamConstraintKind.Class,
                        classId = ItemClassId,
                    },
                };
            }
            using var script = new Script(data);
            Pointer unique = Ref(BoxUniqueValueId);
            var target = new WriteTarget
            {
                pointer = unique,
                typeInfo = SetOf(new GenericTypeInfo
                {
                    type = MemberKind.Generic,
                    required = true,
                    ownerClassId = BoxClassId,
                    genericParamId = BoxParamId,
                }),
                writability = WritabilityKind.Save,
            };

            script.Mutate(target, CollectionMutationKind.Add, Ref("box-a"));
            CollectionAssert.AreEqual(new[] { "box-a" }, script.EntryIds(BoxUniqueValueId));
            Assert.AreEqual(true, script.Eval(Contains(unique, Ref("box-a"), reference: constrained)));
            // A free value with box-a's Name is another row: it is imported.
            script.client.SetWritableValue(NeoValueOwnership.Session, new StringMemberValue { id = "loose-name", value = "Ann" });
            script.client.SetWritableValue(NeoValueOwnership.Session, Object("loose", ItemClassId, new()
            {
                ["Name"] = "loose-name"
            }));
            Assert.AreEqual(false, script.Eval(Contains(unique, Ref("loose"), reference: constrained)));

            script.Mutate(target, CollectionMutationKind.Add, Ref("loose"));

            Assert.AreEqual(2, script.EntryIds(BoxUniqueValueId).Length);
            Assert.AreEqual(true, script.Eval(Contains(unique, Ref("box-a"), reference: constrained)));
        }

        /// <summary>
        /// A <c>Set&lt;T&gt;</c> parameter dispatches its mutations on the
        /// container it holds: an owned Set keys its entries, a Lookup set
        /// keys its selected ids.
        /// </summary>
        [Test]
        public void SetParameter_HoldsAnOwnedSetOrALookupSet([Values(AlliesValueId, PickedValueId)] string held)
        {
            using var script = new Script(BuildProjectData());
            script.scope["crew"] = script.Eval(Ref(held));
            var crew = new VariablePointer { type = PointerKind.Variable, variableId = "crew" };
            var target = new WriteTarget
            {
                pointer = crew,
                typeInfo = new LookupTypeInfo
                {
                    type = MemberKind.Lookup,
                    required = true,
                    entryTypeInfo = ItemType,
                },
                writability = WritabilityKind.Local,
            };

            script.Mutate(target, CollectionMutationKind.Add, Ref("ally-a"));
            CollectionAssert.AreEqual(new[] { "ally-a", "ally-b" }, script.EntryIds(held), "ally-a is already held");
            Assert.AreEqual(true, script.Eval(Contains(crew, Ref("ally-a"), reference: true)));

            script.Mutate(target, CollectionMutationKind.Remove, Ref("ally-a"));

            CollectionAssert.AreEqual(new[] { "ally-b" }, script.EntryIds(held));
            Assert.AreEqual(false, script.Eval(Contains(crew, Ref("ally-a"), reference: true)));
        }

        /// <summary>One script run's client, context, and scope.</summary>
        private sealed class Script : System.IDisposable
        {
            internal readonly NeoClient client;
            internal readonly NSGetterEvaluator.Context ctx;
            internal readonly Dictionary<string, object?> scope = new();

            internal Script(ProjectData data)
            {
                client = NeoTestSaveStack.ClientFromSchema(data);
                ctx = new NSGetterEvaluator.Context(client, null, null);
            }

            internal object? Eval(Pointer pointer) => NSGetterEvaluator.EvaluatePointer(pointer, scope, ctx);

            internal void Mutate(WriteTarget target, string mutation, params Pointer[] args)
            {
                NeoScriptExecutor.Execute(client, new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = System.Array.Empty<Variable>(),
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[]
                    {
                        new CollectionCallInstruction
                        {
                            type = InstructionKind.CollectionCall,
                            target = target,
                            mutation = mutation,
                            args = args,
                        },
                    },
                }, scope, ctx);
            }

            internal string[] EntryIds(string rowId)
            {
                Assert.IsTrue(client.TryGetValue(rowId, out ArrayMemberValue? row), $"no row '{rowId}'");
                return row!.value!;
            }

            internal double?[] Numbers(string rowId) => EntryIds(rowId)
                .Select(id => client.TryGetValue(id, out NumberMemberValue? entry) ? entry.value : null)
                .ToArray();

            public void Dispose() => client.Dispose();
        }

        private const string ItemClassId = "item-class";
        private const string BoxClassId = "box-class";
        private const string BoxParamId = "box-param-t";
        private const string LuckyValueId = "lucky";
        private const string AlliesValueId = "allies";
        private const string PickedValueId = "picked";
        private const string BoxUniqueValueId = "box-unique";

        private static readonly ClassTypeInfo ItemType = new()
        {
            type = MemberKind.Class,
            required = true,
            classId = ItemClassId,
        };

        private static CollectionTypeInfo SetOf(TypeInfo entry) => new()
        {
            type = MemberKind.Set,
            required = true,
            entryTypeInfo = entry,
        };

        private static Pointer Ref(string valueId) => new ReferencePointer
        {
            type = PointerKind.Reference,
            valueId = valueId,
        };

        private static Pointer Int(int value) => new ValuePointer
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                value = JToken.FromObject(value),
            },
        };

        private static Pointer ToSet(string variableId, bool reference) => new FunctionPointer
        {
            type = PointerKind.Function,
            function = new CollectionQueryFunction
            {
                type = FunctionKind.CollectionQuery,
                info = new FunctionCollectionQueryInfo
                {
                    op = "ToSet",
                    collectionPointer = new VariablePointer { type = PointerKind.Variable, variableId = variableId },
                    reference = reference,
                },
            },
        };

        private static Pointer Contains(Pointer collection, Pointer value, bool reference) => new FunctionPointer
        {
            type = PointerKind.Function,
            function = new ContainsFunction
            {
                type = FunctionKind.Contains,
                info = new FunctionCollectionContainsInfo
                {
                    collectionPointer = collection,
                    valuePointer = value,
                    reference = reference,
                },
            },
        };

        /// <summary>
        /// Save root with an Int Set, an Item Set, a multi-select Item Lookup,
        /// and a <c>Box&lt;T&gt;</c> whose <c>Set&lt;T&gt;</c> is bound to Item.
        /// ally-a and box-a share a Name, so only identity tells them apart.
        /// </summary>
        private static ProjectData BuildProjectData()
        {
            var required = NeoMemberRequirementKind.Required;
            var members = new JsonMember[]
            {
                RootMember("root-assets", "root-assets-value", "root-class"),
                RootMember("root-save", "root-save-value", "save-root-class"),
                RootMember("root-session", "root-session-value", "root-class"),
                new SetMember { id = "lucky-member", name = "Lucky", kind = MemberKind.Set, entryMemberId = "lucky-entry", Requirement = required },
                new IntMember { id = "lucky-entry", name = "Lucky Entry", kind = MemberKind.Int, Requirement = required },
                new SetMember { id = "allies-member", name = "Allies", kind = MemberKind.Set, entryMemberId = "ally-entry", Requirement = required },
                new ClassMember { id = "ally-entry", name = "Ally", kind = MemberKind.Class, DeclaredClassId = ItemClassId, Requirement = required },
                new LookupMember
                {
                    id = "picked-member",
                    name = "Picked",
                    kind = MemberKind.Lookup,
                    declaredTypeInfo = ItemType,
                    Selection = NeoMemberSelectionKind.Multi,
                    Requirement = required,
                },
                new ClassMember { id = "box-member", name = "Box", kind = MemberKind.Class, DeclaredClassId = BoxClassId, Requirement = required },
                new SetMember { id = "box-unique-member", name = "Unique", kind = MemberKind.Set, entryMemberId = "box-entry", Requirement = required },
                new GenericMember { id = "box-entry", name = "Entry", kind = MemberKind.Generic, genericParamId = BoxParamId, Requirement = required },
                new ClassMember { id = "box-binding", name = "T", kind = MemberKind.Class, DeclaredClassId = ItemClassId, Requirement = required },
                new StringMember { id = "item-name", name = "Name", kind = MemberKind.String },
            };
            var bindings = TestTypeBindings.Stamp((BoxParamId, TestTypeBindings.Class(ItemClassId, required == NeoMemberRequirementKind.Required)));
            var values = new MemberValue[]
            {
                Object("root-assets-value", "root-class", new()),
                Object("root-session-value", "root-class", new()),
                Object("root-save-value", "save-root-class", new()
                {
                    ["Lucky"] = LuckyValueId,
                    ["Allies"] = AlliesValueId,
                    ["Picked"] = PickedValueId,
                    ["Box"] = "box",
                }),
                new ArrayMemberValue { id = LuckyValueId, value = new[] { "lucky-3", "lucky-7" } },
                new NumberMemberValue { id = "lucky-3", value = 3 },
                new NumberMemberValue { id = "lucky-7", value = 7 },
                new ArrayMemberValue { id = AlliesValueId, value = new[] { "ally-a", "ally-b" } },
                Object("ally-a", ItemClassId, new() { ["Name"] = "ally-a-name" }),
                new StringMemberValue { id = "ally-a-name", value = "Ann" },
                Object("ally-b", ItemClassId, new() { ["Name"] = "ally-b-name" }),
                new StringMemberValue { id = "ally-b-name", value = "Bo" },
                new ArrayMemberValue { id = PickedValueId, value = new[] { "ally-a", "ally-b" } },
                new ObjectMemberValue
                {
                    id = "box",
                    classId = BoxClassId,
                    genericBindings = bindings,
                    value = new Dictionary<string, string> { ["Unique"] = BoxUniqueValueId },
                },
                new ArrayMemberValue { id = BoxUniqueValueId, genericBindings = bindings, value = new[] { "box-a" } },
                Object("box-a", ItemClassId, new() { ["Name"] = "box-a-name" }),
                new StringMemberValue { id = "box-a-name", value = "Ann" },
            };
            var classes = new[]
            {
                Class("root-class", new()),
                Class("save-root-class", new()
                {
                    ["Lucky"] = "lucky-member",
                    ["Allies"] = "allies-member",
                    ["Picked"] = "picked-member",
                    ["Box"] = "box-member",
                }),
                Class(ItemClassId, new() { ["Name"] = "item-name" }),
                Class(BoxClassId, new() { ["Unique"] = "box-unique-member" }),
            };
            classes[3].genericParams = new List<GenericParamDeclaration> { new() { id = BoxParamId, name = "T" } };
            foreach (JsonMember member in members)
                member.projectId = "project-sets";

            return new ProjectData
            {
                project = new Project
                {
                    id = "project-sets",
                    _id = "project-sets",
                    name = "Sets",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = members.ToDictionary(member => member.id),
                values = values.ToDictionary(value => value.id),
                classes = classes.ToDictionary(schemaClass => schemaClass.id),
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
        }

        private static ClassMember RootMember(string id, string valueId, string classId) => new()
        {
            id = id,
            name = id,
            kind = MemberKind.Class,
            Requirement = NeoMemberRequirementKind.Required,
            valueId = valueId,
            DeclaredClassId = classId,
        };

        private static ObjectMemberValue Object(string id, string classId, Dictionary<string, string> record) => new()
        {
            id = id,
            classId = classId,
            value = record,
        };

        private static NeoSchemaClass Class(string id, Dictionary<string, string> schema) => new()
        {
            id = id,
            projectId = "project-sets",
            name = id,
            schema = schema,
        };
    }
}
