// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.NeoScript.Hashing;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>P127 hashing behavior the shared fixture doesn't pin.</summary>
    public class P127HashingTests
    {
        [TestCase(1)]
        [TestCase(3)]
        public void MemoizedKeysSurviveInsertRemoveAndClearInEachConsumer(int size)
        {
            var equality = EqualityComparer<int>.Default;
            var first = new NeoHashTable<int, int>(equality, NeoHashTableKind.Dictionary, size);
            for (int i = 0; i < size; i++)
                first.Add(i, i, NeoInsertBehavior.Throw);
            var keys = new NeoHashTable<int, int>.KeyIndex(first);
            NeoHashTable<int, int> Bind() => keys.Bind(equality, key => key.ToString(), new int[keys.Capacity]);

            var edited = Bind();
            var cleared = Bind();
            first.Remove(0);
            edited.Add(0, 12, NeoInsertBehavior.Overwrite);
            edited.Add(15, 17, NeoInsertBehavior.Throw);
            cleared.Clear();
            var untouched = Bind();
            Assert.AreEqual(size, untouched.Count);
            Assert.AreEqual(-1, first.IndexOf(0));
            Assert.AreEqual(12, edited.ValueAt(edited.IndexOf(0)));
            Assert.AreEqual(-1, untouched.IndexOf(15));
            Assert.AreEqual(0, untouched.ValueAt(untouched.IndexOf(0)));
            Assert.Zero(cleared.Count);
        }

        [Test]
        public void ReusedSlotsKeepInsertionOrderAndSkipRemovedSuccessors()
        {
            var table = new NeoHashTable<int, int>(EqualityComparer<int>.Default, NeoHashTableKind.Dictionary);
            for (int i = 0; i < 12; ++i)
                table.Add(i, i, NeoInsertBehavior.Throw);
            table.Remove(0);
            table.Remove(2);
            table.Add(12, 12, NeoInsertBehavior.Throw);
            table.Add(13, 13, NeoInsertBehavior.Throw);
            int first = table.FirstSlot;
            Assert.AreEqual(1, table.KeyAt(first));
            table.Remove(1);
            table.Remove(3);
            Assert.AreEqual(4, table.KeyAt(table.NextSlot(first)));
            for (int i = 4; i <= 11; ++i)
                table.Remove(i);
            table.Add(14, 14, NeoInsertBehavior.Throw);
            var copy = NeoHashTable<int, int>.CopyDictionary(table, table.Comparer);
            var keys = new List<int>();
            foreach (int slot in copy.Slots())
                keys.Add(copy.KeyAt(slot));
            CollectionAssert.AreEqual(new[] { 12, 13, 14 }, keys);
            copy.Clear();
            Assert.AreEqual(-1, copy.FirstSlot);
        }

        [Test]
        public void RemovingTheReusedTailPreservesTheNextInsertion()
        {
            var table = new NeoHashTable<int, int>(EqualityComparer<int>.Default, NeoHashTableKind.Dictionary);
            for (int i = 0; i < 3; i++)
                table.Add(i, i, NeoInsertBehavior.Throw);
            Assert.IsTrue(table.Remove(0));
            table.Add(3, 3, NeoInsertBehavior.Throw);
            Assert.IsTrue(table.Remove(3));
            table.Add(4, 4, NeoInsertBehavior.Throw);
            var keys = new List<int>();
            foreach (int slot in table.Slots())
                keys.Add(table.KeyAt(slot));
            Assert.AreEqual(table.Count, keys.Count);
            CollectionAssert.AreEqual(new[] { 1, 2, 4 }, keys);
        }

        [Test]
        public void OrphanValueFoldsFnv1aOverUtf16CodeUnits()
        {
            // FNV-1a("a") = 0xE40C292C and FNV-1a("foobar") = 0xBF9CF968, the reference test vectors.
            Assert.That(NeoEnums.OrphanValue("a"), Is.EqualTo(-1 - (int)(0xE40C292Cu % 0x7FFFFFFFu)));
            Assert.That(NeoEnums.OrphanValue("foobar"), Is.EqualTo(-1 - (int)(0xBF9CF968u % 0x7FFFFFFFu)));
            Assert.That(NeoEnums.OrphanValue(""), Is.EqualTo(-1 - (int)(0x811C9DC5u % 0x7FFFFFFFu)));
        }

        private enum FirstOrphans
        {
            Declared
        }
        private enum SecondOrphans
        {
            Declared
        }

        [Test]
        public void GeneratedOrphanNumbersDoNotDependOnReadOrder()
        {
            var firstA = NeoUndeclaredEnumOptions<FirstOrphans>.FromOptionId("a");
            var firstB = NeoUndeclaredEnumOptions<FirstOrphans>.FromOptionId("foobar");
            var secondB = NeoUndeclaredEnumOptions<SecondOrphans>.FromOptionId("foobar");
            var secondA = NeoUndeclaredEnumOptions<SecondOrphans>.FromOptionId("a");
            Assert.That((int)firstA, Is.EqualTo(-1 - (int)(0xE40C292Cu % 0x7FFFFFFFu)));
            Assert.That((int)firstB, Is.EqualTo(-1 - (int)(0xBF9CF968u % 0x7FFFFFFFu)));
            Assert.That((int)secondA, Is.EqualTo((int)firstA));
            Assert.That((int)secondB, Is.EqualTo((int)firstB));
            Assert.That(NeoUndeclaredEnumOptions<FirstOrphans>.OptionId(firstA), Is.EqualTo("a"));
            Assert.That(NeoUndeclaredEnumOptions<FirstOrphans>.OptionId(firstB), Is.EqualTo("foobar"));
        }

        [Test]
        public void DigitShapesOptionsRoundTripAndUnknownReverseFails()
        {
            foreach (System.Globalization.DigitShapes value in System.Enum.GetValues(typeof(System.Globalization.DigitShapes)))
            {
                Assert.That(NeoDigitShapesOptions.FromOptionId(value.OptionId()), Is.EqualTo(value));
                Assert.That(NeoDigitShapesOptions.IsKnown(value.OptionId()), Is.True);
                Assert.That(value.TextId(), Is.EqualTo(value.ToString()));
                Assert.That(NeoScriptValueMarshaller.EnumOptionId(value), Is.EqualTo(value.OptionId()));
                Assert.That(NeoScriptValueMarshaller.EnumFromOptionId(typeof(System.Globalization.DigitShapes), value.OptionId()), Is.EqualTo(value));
            }
            Assert.That(NeoDigitShapesOptions.ToOptionIds(null), Is.Empty);
            Assert.Throws<System.ArgumentNullException>(() => System.Globalization.DigitShapes.Context.Text());
            Assert.Throws<System.InvalidOperationException>(() => NeoUndeclaredEnumOptions<FirstOrphans>.OptionId((FirstOrphans)123));
        }

        [Test]
        public void RuntimeEnumNumbersFollowDeclarationOrder()
        {
            Assert.That((int)NeoPlayDirection.Forward, Is.Zero);
            Assert.That((int)NeoPlayDirection.Reverse, Is.EqualTo(1));
            Assert.That((int)NeoSpriteMaskInteraction.None, Is.Zero);
            Assert.That((int)NeoSpriteMaskInteraction.VisibleInsideMask, Is.EqualTo(1));
            Assert.That((int)NeoSpriteMaskInteraction.VisibleOutsideMask, Is.EqualTo(2));
        }

        [Test]
        public void EnumOptionsNumberByDeclarationIndexAndPrintOrphanIds()
        {
            var planet = new NeoEnumOptions(new[] { new NeoEnumOption("p1", "Mercury"), new NeoEnumOption("p2", "Venus") });
            Assert.That(planet.NumericValue("p1"), Is.EqualTo(0));
            Assert.That(planet.NumericValue("p2"), Is.EqualTo(1));
            Assert.That(planet.NumericValue("gone"), Is.EqualTo(NeoEnums.OrphanValue("gone")));
            Assert.That(planet.Format("p2", null), Is.EqualTo("Venus"));
            Assert.That(planet.Format("p2", "d"), Is.EqualTo("1"));
            Assert.That(planet.Format("gone", "F"), Is.EqualTo("gone"));
            Assert.That(planet.Format("gone", "D"), Is.EqualTo(NeoEnums.Int32Text(NeoEnums.OrphanValue("gone"))));
        }

        [Test]
        public void Int32TextPrintsInvariantDigits()
        {
            Assert.That(NeoEnums.Int32Text(0), Is.EqualTo("0"));
            Assert.That(NeoEnums.Int32Text(-45), Is.EqualTo("-45"));
            Assert.That(NeoEnums.Int32Text(int.MinValue), Is.EqualTo("-2147483648"));
            Assert.That(NeoEnums.Int32Text(int.MaxValue), Is.EqualTo("2147483647"));
        }

        [Test]
        public void NumberStylesDeclaresNineteenMembersAndNoOptionIdsYet()
        {
            Assert.That(NeoNumberStyles.Members.Count, Is.EqualTo(19));
            Assert.That(NeoNumberStyles.OptionValue("Integer"), Is.Null);
        }

        [Test]
        public void HashTableHashesEachKeyOncePerInsertionAcrossResizes()
        {
            var comparer = new CountingComparer();
            var table = new NeoHashTable<Key, bool>(comparer, NeoHashTableKind.Set);
            for (int key = 0; key < 50; key++)
                table.Add(new Key(key), false, NeoInsertBehavior.None);
            Assert.That(comparer.Hashes, Is.EqualTo(50));
            Assert.That(table.Count, Is.EqualTo(50));
        }

        [Test]
        public void HashTableComparesAnEntryWithItselfAndLookupsLeaveNothingBehind()
        {
            var comparer = new CountingComparer();
            var table = new NeoHashTable<Key, bool>(comparer, NeoHashTableKind.Set);
            var one = new Key(1);
            table.Add(one, false, NeoInsertBehavior.None);
            comparer.Equalities = 0;
            Assert.That(table.Contains(one), Is.True);
            Assert.That(comparer.Equalities, Is.EqualTo(1));
            Assert.That(table.Contains(new Key(3)), Is.False);
            Assert.That(table.Keys(), Is.EqualTo(new[] { one }));
        }

        [Test]
        public void HashTableReusesTheMostRecentlyFreedSlotFirst()
        {
            var table = new NeoHashTable<Key, string>(new CountingComparer(), NeoHashTableKind.Dictionary);
            for (int key = 0; key < 4; key++)
                table.Add(new Key(key), "v" + key, NeoInsertBehavior.Throw);
            table.Remove(new Key(1));
            table.Remove(new Key(2));
            table.Add(new Key(7), "v7", NeoInsertBehavior.Throw);
            table.Add(new Key(8), "v8", NeoInsertBehavior.Throw);
            Assert.That(table.Values(), Is.EqualTo(new[] { "v0", "v8", "v7", "v3" }));
        }

        private sealed class Key
        {
            internal Key(int value)
            {
                Value = value;
            }

            internal int Value
            {
                get;
            }
        }

        private sealed class CountingComparer : IEqualityComparer<Key>
        {
            internal int Hashes
            {
                get;
                private set;
            }

            internal int Equalities
            {
                get;
                set;
            }

            public bool Equals(Key? entry, Key? candidate)
            {
                Equalities++;
                return entry!.Value == candidate!.Value;
            }

            public int GetHashCode(Key key)
            {
                Hashes++;
                return key.Value % 2;
            }
        }
    }
}
