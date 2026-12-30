using System.Collections;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using NwcIO.Model;
using NwcIO.Model.Clash;
using NwcIO.Model.Sets;
using Xunit;

namespace NwcIO.Tests;

public sealed class ClashGroupingTests
{
    [Fact]
    public void NwcXmlClashSerializer_RejectsSelectionConditionWithUnrecognizedTestFromSetReader()
    {
        const string setXml = """
<exchange><selectionsets><selectionset name="S"><findspec mode="all"><conditions>
<condition test="FutureTest"><category><name>Item</name></category><property><name>Name</name></property>
<value><data type="wstring">Wall</data></value></condition>
</conditions></findspec></selectionset></selectionsets></exchange>
""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(setXml));
        var condition = Assert.Single(Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(input))).Conditions);
        var wall = new NwcNode { Id = 1, Name = "Wall", Class = "LcOaNode" };
        // The operator looks like equality, but the condition as read from the set matches nothing
        Assert.Equal(NwcSearchOperator.Equals, condition.Operator);
        Assert.False(condition.Evaluate(wall));

        var test = new NwcClashTest("Filtered")
        {
            SelectionB = NwcClashSelection.FromCondition("Filtered", condition),
        };

        using var stream = new MemoryStream();
        var error = Assert.Throws<NotSupportedException>(() => NwcXmlClashSerializer.Write(stream, [test]));
        Assert.Contains("FutureTest", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, stream.Length);

        using var directStream = new MemoryStream();
        using var xml = XmlWriter.Create(directStream);
        Assert.Throws<NotSupportedException>(() => NwcXmlClashSerializer.WriteDocument(xml, [test]));
        Assert.Equal(0, directStream.Length);

        string path = Path.Combine(Path.GetTempPath(), "nwcio-clash-" + Guid.NewGuid().ToString("N") + ".xml");
        Assert.Throws<NotSupportedException>(() => NwcXmlClashSerializer.Save(path, [test]));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void NwcXmlClashSerializer_WriteDocument_PreservesCarriageReturnsForTheCallerWriter()
    {
        const string name = "L\rR";
        var node = new NwcNode { Id = 1, Name = name, Class = "LcOaNode" };
        var test = new NwcClashTest("Filtered")
        {
            SelectionA = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, name)),
        };

        using var stream = new MemoryStream();
        using (var xml = XmlWriter.Create(stream, new XmlWriterSettings { NewLineHandling = NewLineHandling.Entitize }))
        {
            NwcXmlClashSerializer.WriteDocument(xml, [test]);
        }
        stream.Position = 0;
        var filter = Assert.Single(NwcXmlClashSerializer.Read(stream)).SelectionA.FilterCondition;
        Assert.NotNull(filter);
        Assert.Equal(name, filter.Value);
        Assert.True(filter.Evaluate(node));
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("WriteDocument")]
    [InlineData("Save")]
    public void NwcXmlClashSerializer_NormalizesCrLfOnceInLongFilterValues(string method)
    {
        var tests = Enumerable.Range(1022, 3).Select(length => new NwcClashTest("Filtered")
        {
            SelectionA = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, new string('A', length) + "\r\nZ")),
        }).ToArray();

        using var stream = new MemoryStream();
        List<NwcClashTest> loaded;
        if (method == "Save")
        {
            string path = Path.Join(Path.GetTempPath(), "nwcio-clash-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                NwcXmlClashSerializer.Save(path, tests);
                loaded = NwcXmlClashSerializer.Open(path);
            }
            finally
            {
                File.Delete(path);
            }
        }
        else
        {
            if (method == "Write") NwcXmlClashSerializer.Write(stream, tests);
            else
            {
                using var xml = XmlWriter.Create(stream, new XmlWriterSettings { NewLineHandling = NewLineHandling.Replace });
                NwcXmlClashSerializer.WriteDocument(xml, tests);
            }
            stream.Position = 0;
            loaded = NwcXmlClashSerializer.Read(stream);
        }

        Assert.Equal(tests.Length, loaded.Count);
        for (int i = 0; i < loaded.Count; i++)
        {
            string name = new string('A', 1022 + i) + "\nZ";
            var filter = loaded[i].SelectionA.FilterCondition;
            Assert.NotNull(filter);
            Assert.Equal(name, filter.Value);
            Assert.True(filter.Evaluate(new NwcNode { Id = 1, Name = name, Class = "LcOaNode" }));
        }
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("WriteDocument")]
    [InlineData("Save")]
    public void NwcXmlClashSerializer_KeepsSupplementaryCharactersAtReplayBoundaries(string method)
    {
        string[] values = Enumerable.Range(1023, 3).Select(length => new string('A', length) + "\U0001F6AAZ").ToArray();
        foreach (bool attribute in new[] { false, true })
        {
            var tests = values.Select(value => new NwcClashTest("Boundary")
            {
                Name = attribute ? value : "Boundary",
                SelectionA = attribute ? NwcClashSelection.All() : NwcClashSelection.FromCondition("Filtered",
                    new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, value)),
            }).ToArray();
            using var stream = new MemoryStream();
            List<NwcClashTest> loaded;
            if (method == "Save")
            {
                string path = Path.Join(Path.GetTempPath(), "nwcio-clash-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    File.WriteAllText(path, "Existing report");
                    NwcXmlClashSerializer.Save(path, tests);
                    loaded = NwcXmlClashSerializer.Open(path);
                }
                finally
                {
                    File.Delete(path);
                }
            }
            else
            {
                if (method == "Write") NwcXmlClashSerializer.Write(stream, tests);
                else
                {
                    using var xml = XmlWriter.Create(stream, new XmlWriterSettings { NewLineHandling = NewLineHandling.Entitize });
                    NwcXmlClashSerializer.WriteDocument(xml, tests);
                }
                stream.Position = 0;
                loaded = NwcXmlClashSerializer.Read(stream);
            }

            Assert.Equal(values, loaded.Select(test => attribute ? test.Name : test.SelectionA.FilterCondition!.Value));
        }
    }

    [Theory]
    [InlineData("rule", 0x0001)]
    [InlineData("filter", 0x0001)]
    [InlineData("rule", 0xD800)]
    [InlineData("filter", 0xDC00)]
    [InlineData("rule", 0xFFFE)]
    [InlineData("batch", 0x0001)]
    public void NwcXmlClashSerializer_RejectsInvalidXmlBeforeTouchingTheDestination(string field, int codeUnit)
    {
        const string sentinel = "Existing report";
        byte[] original = Encoding.UTF8.GetBytes(sentinel);
        string invalid = new string('A', 40000) + (char)codeUnit + "Z";
        var valid = new NwcClashTest("First");
        // Make the first test large enough to spill before a later test fails.
        valid.Rules.Add(new NwcClashRule("Large", NwcClashRuleType.Custom, true)
        {
            PropertyValue = new string('V', 40000),
        });
        var bad = new NwcClashTest("Second");
        if (field == "rule")
            bad.Rules.Add(new NwcClashRule("Large", NwcClashRuleType.Custom, true) { PropertyValue = invalid });
        else if (field == "filter")
            bad.SelectionA = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, invalid));
        string batchName = field == "batch" ? invalid : "BatchTest";
        NwcClashTest[] tests = [valid, bad];

        using var stream = new MemoryStream();
        stream.Write(original);
        stream.Position = 3;
        Assert.Throws<ArgumentException>(() => NwcXmlClashSerializer.Write(stream, tests, batchName));
        Assert.Equal(3, stream.Position);
        Assert.Equal(original, stream.ToArray());

        // A caller writer is not preflighted; a standard checking one still rejects the text itself.
        using (var xml = XmlWriter.Create(Stream.Null))
        {
            Assert.Throws<ArgumentException>(() => NwcXmlClashSerializer.WriteDocument(xml, tests, batchName));
        }

        string folder = Path.Join(Path.GetTempPath(), "nwcio-clash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string existing = Path.Join(folder, "report.xml");
            File.WriteAllBytes(existing, original);
            Assert.Throws<ArgumentException>(() => NwcXmlClashSerializer.Save(existing, tests, batchName));
            Assert.Equal(original, File.ReadAllBytes(existing));

            string missingFolder = Path.Join(folder, "missing");
            Assert.Throws<ArgumentException>(() => NwcXmlClashSerializer.Save(Path.Join(missingFolder, "report.xml"), tests, batchName));
            Assert.False(Directory.Exists(missingFolder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("rule")]
    [InlineData("filter")]
    [InlineData("batch")]
    public void NwcXmlClashSerializer_WriteDocument_PreservesTheCallersCharacterPolicy(string field)
    {
        const string invalid = "A\u0001Z";
        const string replaced = "A?Z";
        var test = new NwcClashTest("First");
        if (field == "rule")
            test.Rules.Add(new NwcClashRule("Rule", NwcClashRuleType.Custom, true) { PropertyValue = invalid });
        else if (field == "filter")
            test.SelectionA = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, invalid));
        string batchName = field == "batch" ? invalid : "BatchTest";

        // A writer with character checking disabled keeps writing the character reference it always wrote.
        using (var uncheckedStream = new MemoryStream())
        {
            using (var xml = XmlWriter.Create(uncheckedStream,
                new XmlWriterSettings { CheckCharacters = false, CloseOutput = false }))
            {
                NwcXmlClashSerializer.WriteDocument(xml, [test], batchName);
            }
            Assert.Contains("&#x1;", Encoding.UTF8.GetString(uncheckedStream.ToArray()), StringComparison.Ordinal);
        }

        // A custom writer handles the invalid character itself, also behind a framework writer that adds newline
        // handling or document conformance on top of it.
        (XmlWriterSettings Inner, XmlWriterSettings? Wrapper)[] writers =
        [
            (new() { CloseOutput = false }, null),
            (new() { CloseOutput = false, NewLineHandling = NewLineHandling.None },
                new() { NewLineHandling = NewLineHandling.Replace }),
            (new() { CloseOutput = false, ConformanceLevel = ConformanceLevel.Auto },
                new() { ConformanceLevel = ConformanceLevel.Document }),
        ];
        foreach (var (innerSettings, wrapperSettings) in writers)
        {
            using var stream = new MemoryStream();
            using (var inner = XmlWriter.Create(stream, innerSettings))
            using (var custom = new ReplacingXmlWriter(inner))
            using (var wrapper = wrapperSettings is null ? null : XmlWriter.Create(custom, wrapperSettings))
            {
                Assert.NotSame(custom, wrapper);
                NwcXmlClashSerializer.WriteDocument(wrapper ?? custom, [test], batchName);
            }
            stream.Position = 0;
            var document = XDocument.Load(stream);
            Assert.Equal(field == "batch" ? replaced : "BatchTest",
                Assert.Single(document.Descendants("batchtest")).Attribute("name")?.Value);
            stream.Position = 0;
            var loaded = Assert.Single(NwcXmlClashSerializer.Read(stream));
            if (field == "rule")
                Assert.Equal(replaced, Assert.Single(loaded.Rules).PropertyValue);
            else if (field == "filter")
                Assert.Equal(replaced, loaded.SelectionA.FilterCondition!.Value);
        }
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("WriteDocument")]
    [InlineData("Save")]
    public void NwcXmlClashSerializer_WritesEachStateOfAReusedTest(string method)
    {
        string path = Path.Join(Path.GetTempPath(), "nwcio-clash-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            using var stream = new MemoryStream();
            Write(stream, unrecognizedFirst: false);
            stream.Position = 0;
            var loaded = method == "Save" ? NwcXmlClashSerializer.Open(path) : NwcXmlClashSerializer.Read(stream);
            Assert.Equal(["Walls", "Doors"], loaded.Select(test => test.Name));
            Assert.Equal(["Wall", "Door"], loaded.Select(test => test.SelectionA.FilterCondition!.Value));

            File.Delete(path);
            using var refused = new MemoryStream();
            var error = Assert.Throws<NotSupportedException>(() => Write(refused, unrecognizedFirst: true));
            Assert.Contains("FutureTest", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, refused.Length);
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }

        void Write(MemoryStream stream, bool unrecognizedFirst)
        {
            var tests = ReusedTest(unrecognizedFirst);
            if (method == "Save") NwcXmlClashSerializer.Save(path, tests);
            else if (method == "Write") NwcXmlClashSerializer.Write(stream, tests);
            else
            {
                using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                NwcXmlClashSerializer.WriteDocument(xml, tests);
            }
        }

        // A source that yields one test object twice, changed in between
        static IEnumerable<NwcClashTest> ReusedTest(bool unrecognizedFirst)
        {
            var condition = new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "Wall");
            if (unrecognizedFirst) condition.UnrecognizedTest = "FutureTest";
            var test = new NwcClashTest("Walls") { SelectionA = NwcClashSelection.FromCondition("Filtered", condition) };
            yield return test;
            test.Name = "Doors";
            test.SelectionA = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "Door"));
            yield return test;
        }
    }

    [Theory]
    [InlineData("Write", false)]
    [InlineData("Write", true)]
    [InlineData("WriteDocument", false)]
    [InlineData("WriteDocument", true)]
    [InlineData("Save", false)]
    [InlineData("Save", true)]
    public void NwcXmlClashSerializer_WritesAChangingCollectionInOnePass(string method, bool unrecognizedLater)
    {
        var first = new NwcClashTest("Walls")
        {
            SelectionA = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "Wall")),
        };
        var laterCondition = new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "Door");
        if (unrecognizedLater) laterCondition.UnrecognizedTest = "FutureTest";
        var later = new NwcClashTest("Doors")
        {
            SelectionA = NwcClashSelection.FromCondition("Filtered", laterCondition),
        };
        var tests = new ChangingCollection([first], [later]);

        string path = Path.Join(Path.GetTempPath(), "nwcio-clash-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            using var stream = new MemoryStream();
            if (method == "Save") NwcXmlClashSerializer.Save(path, tests);
            else if (method == "Write") NwcXmlClashSerializer.Write(stream, tests);
            else
            {
                using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                NwcXmlClashSerializer.WriteDocument(xml, tests);
            }

            // A second enumeration would yield another test, with an unknown condition when unrecognizedLater
            Assert.Equal(1, tests.Enumerations);
            Assert.Equal(["Walls"], Read(stream).Select(test => test.Name));
            Assert.Equal(["Wall"], Read(stream).Select(test => test.SelectionA.FilterCondition!.Value));
        }
        finally
        {
            File.Delete(path);
        }

        List<NwcClashTest> Read(MemoryStream stream)
        {
            if (method == "Save") return NwcXmlClashSerializer.Open(path);
            stream.Position = 0;
            return NwcXmlClashSerializer.Read(stream);
        }
    }

    [Theory]
    [InlineData('A')]
    [InlineData(' ')]
    public void NwcXmlClashSerializer_LargeFilterReplayHasBoundedAllocations(char fill)
    {
        var small = MakeTests(1 << 20);
        var large = MakeTests(4 << 20);
        NwcXmlClashSerializer.Write(Stream.Null, small);
        NwcXmlClashSerializer.Write(Stream.Null, large);

        long smallBytes = Measure(small);
        long largeBytes = Measure(large);
        Assert.True(largeBytes < 768 * 1024 && largeBytes <= smallBytes + 128 * 1024,
            $"Allocated {smallBytes} bytes for 1 Mi characters and {largeBytes} bytes for 4 Mi characters.");

        NwcClashTest[] MakeTests(int length) =>
        [
            new NwcClashTest("Filtered")
            {
                SelectionA = NwcClashSelection.FromCondition("Filtered",
                    new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, new string(fill, length))),
                Rules =
                {
                    new NwcClashRule("Large", NwcClashRuleType.Custom, true)
                    {
                        PropertyValue = new string(fill, length),
                    },
                },
            },
        ];

        static long Measure(NwcClashTest[] tests)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            NwcXmlClashSerializer.Write(Stream.Null, tests);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact]
    public void NwcXmlClashSerializer_OrdinaryReportReplayHasLowPerResultAllocations()
    {
        const int count = 5000;
        var test = new NwcClashTest("Large");
        for (int i = 0; i < count; i++)
        {
            test.Results.Add(CreateClash($"Clash {i}", new Vector3d(i, 0, 0), -0.01));
        }
        NwcClashTest[] tests = [test];
        NwcXmlClashSerializer.Write(Stream.Null, tests);

        long before = GC.GetAllocatedBytesForCurrentThread();
        NwcXmlClashSerializer.Write(Stream.Null, tests);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < count * 1500L + 256 * 1024, $"Allocated {allocated} bytes for {count} results.");

        using var output = new MemoryStream();
        NwcXmlClashSerializer.Write(output, tests);
        output.Position = 0;
        var loaded = Assert.Single(NwcXmlClashSerializer.Read(output));
        Assert.Equal(count, loaded.Results.Count);
        Assert.Equal(test.Results[^1].ResultGuid, loaded.Results[^1].ResultGuid);
    }

    [Fact]
    public void NwcXmlClashSerializer_RoundTripsAReportLargerThanTheStagingBuffer()
    {
        var test = new NwcClashTest("Large");
        for (int i = 0; i < 500; i++)
        {
            var clash = CreateClash($"Clash {i}", new Vector3d(i, 0, 0), -0.01);
            clash.Description = new string('d', 200);
            test.Results.Add(clash);
        }

        using var stream = new MemoryStream();
        NwcXmlClashSerializer.Write(stream, new[] { test }.Where(t => t.Name == "Large"));
        stream.Position = 0;
        var loaded = Assert.Single(NwcXmlClashSerializer.Read(stream));
        Assert.Equal(500, loaded.Results.Count);
        Assert.Equal(test.Results[^1].ResultGuid, loaded.Results[^1].ResultGuid);
        Assert.Equal(test.Results[^1].Description, loaded.Results[^1].Description);
    }

    // A caller writer with its own policy: it reports its inner writer's settings but replaces the illegal
    // character itself.
    private sealed class ReplacingXmlWriter(XmlWriter inner) : XmlWriter
    {
        private const char Replaced = '\u0001';

        public override WriteState WriteState => inner.WriteState;
        public override XmlWriterSettings? Settings => inner.Settings;
        public override void Flush() => inner.Flush();
        public override void WriteStartDocument() => inner.WriteStartDocument();
        public override void WriteStartDocument(bool standalone) => inner.WriteStartDocument(standalone);
        public override void WriteEndDocument() => inner.WriteEndDocument();
        public override void WriteDocType(string name, string? pubid, string? sysid, string? subset) => inner.WriteDocType(name, pubid, sysid, subset);
        public override void WriteStartElement(string? prefix, string localName, string? ns) => inner.WriteStartElement(prefix, localName, ns);
        public override void WriteEndElement() => inner.WriteEndElement();
        public override void WriteFullEndElement() => inner.WriteFullEndElement();
        public override void WriteStartAttribute(string? prefix, string localName, string? ns) => inner.WriteStartAttribute(prefix, localName, ns);
        public override void WriteEndAttribute() => inner.WriteEndAttribute();
        public override void WriteCData(string? text) => inner.WriteCData(text);
        public override void WriteComment(string? text) => inner.WriteComment(text);
        public override void WriteProcessingInstruction(string name, string? text) => inner.WriteProcessingInstruction(name, text);
        public override void WriteEntityRef(string name) => inner.WriteEntityRef(name);
        public override void WriteCharEntity(char ch) => inner.WriteCharEntity(ch);
        public override void WriteSurrogateCharEntity(char lowChar, char highChar) => inner.WriteSurrogateCharEntity(lowChar, highChar);
        public override void WriteWhitespace(string? ws) => inner.WriteWhitespace(ws);
        public override void WriteString(string? text) => inner.WriteString(text?.Replace(Replaced, '?'));
        public override void WriteRaw(string data) => inner.WriteRaw(data);
        public override void WriteRaw(char[] buffer, int index, int count) => inner.WriteRaw(buffer, index, count);
        public override void WriteBase64(byte[] buffer, int index, int count) => inner.WriteBase64(buffer, index, count);
        public override string? LookupPrefix(string ns) => inner.LookupPrefix(ns);

        public override void WriteChars(char[] buffer, int index, int count)
        {
            int hit = Array.IndexOf(buffer, Replaced, index, index + count);
            if (hit < 0)
            {
                inner.WriteChars(buffer, index, count);
                return;
            }
            char[] copy = buffer.AsSpan(index, count).ToArray();
            for (int i = 0; i < copy.Length; i++)
            {
                if (copy[i] == Replaced) copy[i] = '?';
            }
            inner.WriteChars(copy, 0, copy.Length);
        }
    }

    private sealed class ChangingCollection(NwcClashTest[] first, NwcClashTest[] later) : ICollection<NwcClashTest>
    {
        public int Enumerations { get; private set; }

        public int Count => first.Length;
        public bool IsReadOnly => true;

        public IEnumerator<NwcClashTest> GetEnumerator()
        {
            var items = Enumerations++ == 0 ? first : later;
            return ((IEnumerable<NwcClashTest>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Add(NwcClashTest item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Contains(NwcClashTest item) => Array.IndexOf(first, item) >= 0;
        public void CopyTo(NwcClashTest[] array, int arrayIndex) => first.CopyTo(array, arrayIndex);
        public bool Remove(NwcClashTest item) => throw new NotSupportedException();
    }

    [Fact]
    public void NwcXmlClashSerializer_PreservesIdentitiesRulesDatesAndSelections()
    {
        var date = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(3)).AddTicks(1234567);
        var test = new NwcClashTest("Roundtrip", NwcClashTestType.Clearance, 0.125)
        {
            SelectionA = NwcClashSelection.FromSet("Set A"),
            SelectionB = NwcClashSelection.FromCondition("Filtered",
                new NwcSearchCondition("Item", "Name", NwcSearchOperator.Contains, "Pipe")),
        };
        test.SelectionA.SetNames.Add("Set B");
        test.SelectionA.ExplicitNodeIds.AddRange([17, 42]);
        test.SelectionB.ExplicitNodeIds.Add(99);
        foreach (var type in Enum.GetValues<NwcClashRuleType>())
        {
            test.Rules.Add(new NwcClashRule(type.ToString(), type, type != NwcClashRuleType.Custom)
            {
                Threshold = 0.123456789123,
                SetA = "Set A",
                SetB = "Set B",
                PropertyName = "Material",
                PropertyValue = "Steel",
            });
        }
        var group = new NwcClashGroup("Group", NwcClashStatus.Reviewed)
        {
            Description = "Grouped clashes",
            AssignedTo = "alice",
            ApprovedBy = "carol",
            GridLocation = "B-2",
            CreatedDate = date,
        };
        var grouped = CreateClash("Grouped", new Vector3d(1, 2, 3), -0.02);
        var standalone = CreateClash("Standalone", new Vector3d(4, 5, 6), -0.03);
        foreach (var result in new[] { grouped, standalone })
        {
            result.CreatedDate = date.AddDays(1);
            result.AssignedTo = "bob";
            result.ApprovedBy = "dave";
            result.GridLocation = "A-1";
            result.Description = "Result description";
            result.Comments.Add(new NwcClashComment("Resolved independently", "erin", NwcClashStatus.Resolved)
            {
                Id = 37,
                Date = date.AddHours(2),
            });
        }
        group.Comments.Add(new NwcClashComment("Group comment", "frank", NwcClashStatus.Approved)
        {
            Id = 81,
            Date = date.AddHours(4),
        });
        group.AddClash(grouped);
        test.Groups.Add(group);
        test.AddResult(standalone);

        using var stream = new MemoryStream();
        NwcXmlClashSerializer.Write(stream, [test]);
        stream.Position = 0;
        var loaded = Assert.Single(NwcXmlClashSerializer.Read(stream));

        Assert.Equal(test.TestGuid, loaded.TestGuid);
        Assert.Equal(test.Name, loaded.Name);
        Assert.Equal(test.TestType, loaded.TestType);
        Assert.Equal(test.Tolerance, loaded.Tolerance);
        Assert.Equal(test.Status, loaded.Status);
        foreach (var pair in new[] { (test.SelectionA, loaded.SelectionA), (test.SelectionB, loaded.SelectionB) })
        {
            Assert.Equal(pair.Item1.Name, pair.Item2.Name);
            Assert.Equal(pair.Item1.SetNames, pair.Item2.SetNames);
            Assert.Equal(pair.Item1.ExplicitNodeIds, pair.Item2.ExplicitNodeIds);
        }
        var condition = Assert.IsType<NwcSearchCondition>(loaded.SelectionB.FilterCondition);
        Assert.Equal("Item", condition.Category);
        Assert.Equal("Name", condition.Property);
        Assert.Equal(NwcSearchOperator.Contains, condition.Operator);
        Assert.Equal("Pipe", condition.Value);
        Assert.Equal(test.Rules.Count, loaded.Rules.Count);
        for (var i = 0; i < test.Rules.Count; i++)
        {
            var expected = test.Rules[i];
            var actual = loaded.Rules[i];
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.RuleType, actual.RuleType);
            Assert.Equal(expected.Enabled, actual.Enabled);
            Assert.Equal(expected.Threshold, actual.Threshold);
            Assert.Equal(expected.SetA, actual.SetA);
            Assert.Equal(expected.SetB, actual.SetB);
            Assert.Equal(expected.PropertyName, actual.PropertyName);
            Assert.Equal(expected.PropertyValue, actual.PropertyValue);
        }
        Assert.True(loaded.Rules.Single(r => r.RuleType == NwcClashRuleType.IgnoreMinPenetration).ShouldIgnore(standalone));
        var loadedGroup = Assert.Single(loaded.Groups);
        Assert.Equal(group.GroupGuid, loadedGroup.GroupGuid);
        Assert.Equal(group.Name, loadedGroup.Name);
        Assert.Equal(group.Status, loadedGroup.Status);
        Assert.Equal(group.Description, loadedGroup.Description);
        Assert.Equal(group.AssignedTo, loadedGroup.AssignedTo);
        Assert.Equal(group.ApprovedBy, loadedGroup.ApprovedBy);
        Assert.Equal(group.GridLocation, loadedGroup.GridLocation);
        Assert.True(group.CreatedDate.EqualsExact(loadedGroup.CreatedDate));
        AssertComment(Assert.Single(group.Comments), Assert.Single(loadedGroup.Comments));
        foreach (var pair in new[] { (grouped, Assert.Single(loadedGroup.Clashes)), (standalone, Assert.Single(loaded.Results)) })
        {
            Assert.Equal(pair.Item1.ResultGuid, pair.Item2.ResultGuid);
            Assert.Equal(pair.Item1.Name, pair.Item2.Name);
            Assert.Equal(pair.Item1.Status, pair.Item2.Status);
            Assert.Equal(pair.Item1.Description, pair.Item2.Description);
            Assert.Equal(pair.Item1.AssignedTo, pair.Item2.AssignedTo);
            Assert.Equal(pair.Item1.ApprovedBy, pair.Item2.ApprovedBy);
            Assert.Equal(pair.Item1.GridLocation, pair.Item2.GridLocation);
            Assert.Equal(pair.Item1.ClashPoint, pair.Item2.ClashPoint);
            Assert.Equal(pair.Item1.Distance, pair.Item2.Distance);
            Assert.True(pair.Item1.CreatedDate.EqualsExact(pair.Item2.CreatedDate));
            AssertComment(Assert.Single(pair.Item1.Comments), Assert.Single(pair.Item2.Comments));
        }
        using var bcf = new MemoryStream();
        NwcClashBcfExporter.Write(bcf, loaded);
        bcf.Position = 0;
        using var zip = new ZipArchive(bcf, ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry($"{group.GroupGuid:D}/markup.bcf"));
        Assert.NotNull(zip.GetEntry($"{standalone.ResultGuid:D}/markup.bcf"));
    }

    private static void AssertComment(NwcClashComment expected, NwcClashComment actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Author, actual.Author);
        Assert.Equal(expected.Body, actual.Body);
        Assert.Equal(expected.Status, actual.Status);
        Assert.True(expected.Date.EqualsExact(actual.Date));
    }

    [Fact]
    public void NwcXmlClashSerializer_ReadsLegacyDefaultsAndComponentDates()
    {
        var before = DateTimeOffset.UtcNow;
        var loaded = Assert.Single(NwcXmlClashSerializer.ParseDocument(XDocument.Parse("""
            <exchange><batchtest><classtests><classtest name="Legacy">
              <rules><rule name="Old" enabled="1"/><rule name="Unknown" type="999" enabled="0"/></rules>
              <clashresults>
                <clashgroup name="Old group"><clashresults/></clashgroup>
                <clashresult status="reviewed" guid="invalid">
                  <createddate><date year="2020" month="1" day="2" hour="3" minute="4" second="5"/></createddate>
                  <comments><comment><body>Old comment</body></comment></comments>
                </clashresult>
              </clashresults>
            </classtest></classtests></batchtest></exchange>
            """)));
        Assert.NotEqual(Guid.Empty, loaded.TestGuid);
        Assert.Equal("All", loaded.SelectionA.Name);
        Assert.Equal("All", loaded.SelectionB.Name);
        Assert.All(loaded.Rules, r =>
        {
            Assert.Equal(NwcClashRuleType.Custom, r.RuleType);
            Assert.Equal(0.001, r.Threshold);
        });
        var group = Assert.Single(loaded.Groups);
        Assert.InRange(group.CreatedDate, before, DateTimeOffset.UtcNow);
        Assert.NotEqual(Guid.Empty, group.GroupGuid);
        var result = Assert.Single(loaded.Results);
        Assert.NotEqual(Guid.Empty, result.ResultGuid);
        Assert.Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero), result.CreatedDate);
        var comment = Assert.Single(result.Comments);
        Assert.Equal(1, comment.Id);
        Assert.Equal(NwcClashStatus.Reviewed, comment.Status);
        Assert.InRange(comment.Date, before, DateTimeOffset.UtcNow);
    }

    [Fact]
    public void GroupByProximity_ClustersNearbyClashesIntoGroups()
    {
        var test = new NwcClashTest("ProximityTest");

        // Cluster 1 near origin
        var c1 = CreateClash("Clash 1", new Vector3d(0, 0, 0), -0.05);
        var c2 = CreateClash("Clash 2", new Vector3d(0.2, 0.1, 0), -0.08);

        // Cluster 2 far away near (50, 50, 10)
        var c3 = CreateClash("Clash 3", new Vector3d(50, 50, 10), -0.12);
        var c4 = CreateClash("Clash 4", new Vector3d(50.3, 49.8, 10.1), -0.04);

        // Standalone clash
        var c5 = CreateClash("Clash 5", new Vector3d(200, 200, 0), -0.02);

        test.Results.AddRange([c1, c2, c3, c4, c5]);

        int groupsCreated = NwcClashGrouper.GroupByProximity(test, clusterDistance: 2.0, minClusterSize: 2);

        Assert.Equal(2, groupsCreated);
        Assert.Equal(2, test.Groups.Count);
        Assert.Single(test.Results); // c5 remains ungrouped
        Assert.Equal("Clash 5", test.Results[0].Name);
        Assert.Equal(5, test.TotalClashCount);

        // Verify group 1
        var g1 = test.Groups[0];
        Assert.Equal(2, g1.Clashes.Count);
        Assert.NotNull(g1.Viewpoint);
        Assert.True(Math.Abs(g1.ClashPoint.X - 0.1) < 0.2);
        Assert.Equal(-0.08, g1.Distance); // Worst penetration

        // Verify group 2
        var g2 = test.Groups[1];
        Assert.Equal(2, g2.Clashes.Count);
        Assert.NotNull(g2.Viewpoint);
        Assert.True(Math.Abs(g2.ClashPoint.X - 50.15) < 0.2);
        Assert.Equal(-0.12, g2.Distance); // Worst penetration
    }

    [Fact]
    public void GroupByProximity_WritesTheDistanceWithoutTheCurrentCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            var test = new NwcClashTest("Culture");
            test.Results.AddRange([CreateClash("A", new Vector3d(0, 0, 0), -0.05), CreateClash("B", new Vector3d(0.1, 0, 0), -0.05)]);

            NwcClashGrouper.GroupByProximity(test, clusterDistance: 0.5, minClusterSize: 2);

            Assert.Equal("Spatial cluster of 2 clashes within 0.50 document units proximity.", Assert.Single(test.Groups).Description);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void GroupByProximity_KeepsTransitiveClustersAndInputOrderAcrossCells()
    {
        var test = new NwcClashTest("Grid");
        double[] coordinates = [2, -1, 30, 0, 1, 31, 40, 1e20, 1e20];
        var clashes = coordinates.Select((x, i) => CreateClash($"Clash {i}", new Vector3d(x, 0, 0), 0)).ToArray();
        test.Results.AddRange(clashes);

        Assert.Equal(3, NwcClashGrouper.GroupByProximity(test, clusterDistance: 1));
        Assert.Equal([clashes[0], clashes[1], clashes[3], clashes[4]], test.Groups[0].Clashes);
        Assert.Equal([clashes[2], clashes[5]], test.Groups[1].Clashes);
        Assert.Equal([clashes[7], clashes[8]], test.Groups[2].Clashes);
        Assert.Same(clashes[6], Assert.Single(test.Results));
    }

    [Fact]
    public void GroupByPrimaryElement_BundlesByItem1()
    {
        var test = new NwcClashTest("ElementTest");

        var c1 = CreateClash("C1", new Vector3d(0, 0, 0), -0.01, item1Name: "Pipe-101", guid1: "GUID-PIPE-101");
        var c2 = CreateClash("C2", new Vector3d(1, 0, 0), -0.02, item1Name: "Pipe-101", guid1: "GUID-PIPE-101");
        var c3 = CreateClash("C3", new Vector3d(2, 0, 0), -0.03, item1Name: "Pipe-101", guid1: "GUID-PIPE-101");
        var c4 = CreateClash("C4", new Vector3d(5, 5, 0), -0.01, item1Name: "Duct-202", guid1: "GUID-DUCT-202");

        test.Results.AddRange([c1, c2, c3, c4]);

        int count = NwcClashGrouper.GroupByPrimaryElement(test, minGroupSize: 2);

        Assert.Equal(1, count);
        Assert.Single(test.Groups);
        Assert.Equal(3, test.Groups[0].Clashes.Count);
        Assert.Single(test.Results);
        Assert.Equal("C4", test.Results[0].Name);
    }

    [Fact]
    public void GroupByGrid_BundlesByGridLocation()
    {
        var test = new NwcClashTest("GridTest");

        var c1 = CreateClash("C1", new Vector3d(0, 0, 0), -0.01);
        c1.GridLocation = "A-1";
        var c2 = CreateClash("C2", new Vector3d(0.5, 0, 0), -0.02);
        c2.GridLocation = "A-1";

        var c3 = CreateClash("C3", new Vector3d(20, 0, 0), -0.01);
        c3.GridLocation = "B-2";
        var c4 = CreateClash("C4", new Vector3d(20.5, 0, 0), -0.02);
        c4.GridLocation = "B-2";

        test.Results.AddRange([c1, c2, c3, c4]);

        int count = NwcClashGrouper.GroupByGrid(test, minGroupSize: 2);

        Assert.Equal(2, count);
        Assert.Equal(2, test.Groups.Count);
        Assert.Empty(test.Results);
    }

    [Fact]
    public void GroupByLayer_BundlesByLayerPairs()
    {
        var test = new NwcClashTest("LayerTest");

        var c1 = CreateClash("C1", new Vector3d(0, 0, 0), -0.01, item1Layer: "HVAC", item2Layer: "Structure");
        var c2 = CreateClash("C2", new Vector3d(1, 0, 0), -0.02, item1Layer: "HVAC", item2Layer: "Structure");
        var c3 = CreateClash("C3", new Vector3d(2, 0, 0), -0.03, item1Layer: "Plumbing", item2Layer: "Structure");

        test.Results.AddRange([c1, c2, c3]);

        int count = NwcClashGrouper.GroupByLayer(test, minGroupSize: 2);

        Assert.Equal(1, count);
        Assert.Single(test.Groups);
        Assert.Equal(2, test.Groups[0].Clashes.Count);
        Assert.Single(test.Results);
        Assert.Equal("C3", test.Results[0].Name);
    }

    [Fact]
    public void UngroupAll_RestoresAllClashesToRootResults()
    {
        var test = new NwcClashTest("UngroupTest");
        var c1 = CreateClash("C1", new Vector3d(0, 0, 0), -0.01);
        var c2 = CreateClash("C2", new Vector3d(0.1, 0, 0), -0.02);
        var c3 = CreateClash("C3", new Vector3d(50, 0, 0), -0.03);
        test.Results.AddRange([c1, c2, c3]);

        NwcClashGrouper.GroupByProximity(test, clusterDistance: 1.0);
        Assert.Single(test.Groups);
        Assert.Single(test.Results);

        NwcClashGrouper.UngroupAll(test);

        Assert.Empty(test.Groups);
        Assert.Equal(3, test.Results.Count);
    }

    [Fact]
    public void NwcXmlClashSerializer_RoundtripsGroupsCorrectly()
    {
        var originalTest = new NwcClashTest("XmlGroupTest");
        var group = new NwcClashGroup("Cluster Alpha", NwcClashStatus.Active)
        {
            Description = "Test group description",
        };

        var c1 = CreateClash("Clash Alpha 1", new Vector3d(10.0, 20.0, 5.0), -0.10);
        var c2 = CreateClash("Clash Alpha 2", new Vector3d(11.0, 20.5, 5.0), -0.15);
        group.AddClash(c1);
        group.AddClash(c2);

        originalTest.Groups.Add(group);

        var standalone = CreateClash("Standalone Clash", new Vector3d(100, 100, 0), -0.01);
        originalTest.Results.Add(standalone);

        // Serialize to XML
        using var ms = new MemoryStream();
        NwcXmlClashSerializer.Write(ms, [originalTest]);
        byte[] xmlBytes = ms.ToArray();
        string xmlText = Encoding.UTF8.GetString(xmlBytes);

        Assert.Contains("<clashgroup", xmlText, StringComparison.Ordinal);
        Assert.Contains("name=\"Cluster Alpha\"", xmlText, StringComparison.Ordinal);
        Assert.Contains("name=\"Clash Alpha 1\"", xmlText, StringComparison.Ordinal);
        Assert.Contains("name=\"Standalone Clash\"", xmlText, StringComparison.Ordinal);

        // Deserialize back
        using var readMs = new MemoryStream(xmlBytes);
        var loadedTests = NwcXmlClashSerializer.Read(readMs);

        Assert.Single(loadedTests);
        var loadedTest = loadedTests[0];
        Assert.Equal("XmlGroupTest", loadedTest.Name);
        Assert.Single(loadedTest.Groups);
        Assert.Single(loadedTest.Results);

        var loadedGroup = loadedTest.Groups[0];
        Assert.Equal("Cluster Alpha", loadedGroup.Name);
        Assert.Equal("Test group description", loadedGroup.Description);
        Assert.Equal(2, loadedGroup.Clashes.Count);
        Assert.Equal("Clash Alpha 1", loadedGroup.Clashes[0].Name);
        Assert.Equal("Clash Alpha 2", loadedGroup.Clashes[1].Name);
        Assert.Equal(3, loadedTest.TotalClashCount);
    }

    [Fact]
    public void NwcClashBcfExporter_ExportsGroupedClashesToBcfZip()
    {
        var test = new NwcClashTest("BcfGroupTest");
        var group = new NwcClashGroup("HVAC vs Pipes", NwcClashStatus.Active)
        {
            Description = "Clash cluster along corridor A",
        };

        var c1 = CreateClash("Clash 1", new Vector3d(5.1, 10.0, 3.0), -0.05, guid1: "03X9Wk_0f8pQ123456789A", guid2: "15Y9Wk_0f8pQ123456789B");
        var c2 = CreateClash("Clash 2", new Vector3d(4.9, 10.2, 3.1), -0.075, guid1: "03X9Wk_0f8pQ123456789A", guid2: "22Z9Wk_0f8pQ123456789C");
        group.AddClash(c1);
        group.AddClash(c2);
        test.Groups.Add(group);

        using var ms = new MemoryStream();
        NwcClashBcfExporter.Write(ms, test);

        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var bcfVersionEntry = zip.GetEntry("bcf.version");
        Assert.NotNull(bcfVersionEntry);

        var markupEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("markup.bcf", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(markupEntry);

        using var reader = new StreamReader(markupEntry.Open());
        string markupXml = reader.ReadToEnd();
        Assert.Contains("TopicType=\"ClashGroup\"", markupXml, StringComparison.Ordinal);
        Assert.Contains("[Group] HVAC vs Pipes (2 items)", markupXml, StringComparison.Ordinal);
        Assert.Contains("Clash Group: HVAC vs Pipes with 2 collisions", markupXml, StringComparison.Ordinal);

        var viewpointEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("viewpoint.bcfv", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(viewpointEntry);
    }

    private static NwcClashTest CreateGroupedTest()
    {
        var test = new NwcClashTest("Grouped");
        test.Results.AddRange(
        [
            CreateClash("c1", new Vector3d(0, 0, 0), -0.05),
            CreateClash("c2", new Vector3d(0.2, 0, 0), -0.05),
            CreateClash("c3", new Vector3d(50, 0, 0), -0.05),
            CreateClash("c4", new Vector3d(50.3, 0, 0), -0.05),
            CreateClash("c5", new Vector3d(200, 0, 0), -0.05),
        ]);
        NwcClashGrouper.GroupByProximity(test, clusterDistance: 2.0, minClusterSize: 2);
        Assert.Equal(2, test.Groups.Count);
        Assert.Single(test.Results);
        return test;
    }

    private static int CountTopics(Stream bcf)
    {
        bcf.Position = 0;
        using var zip = new ZipArchive(bcf, ZipArchiveMode.Read, leaveOpen: true);
        return zip.Entries.Count(e => e.FullName.EndsWith("/markup.bcf", StringComparison.Ordinal));
    }

    [Fact]
    public void Document_ExportClashBcf_IncludesGroupedClashes()
    {
        var doc = new NwcDocumentBuilder().SetFileInfo("Model.nwc").Build();
        doc.ClashTests.Add(CreateGroupedTest());

        using var ms = new MemoryStream();
        doc.ExportClashBcf(ms);

        Assert.Equal(3, CountTopics(ms)); // 2 groups + 1 ungrouped clash
    }

    [Fact]
    public void Assembly_And_Matrix_ExportClashBcf_IncludeGroupedClashes()
    {
        var assembly = NwcAssembly.Create("Asm");
        assembly.ClashTests.Add(CreateGroupedTest());
        var matrix = new NwcClashMatrix("Matrix");
        matrix.Cells.Add(new NwcClashMatrixCell("A", "B") { ExecutedTest = CreateGroupedTest() });

        string assemblyPath = Path.Combine(Path.GetTempPath(), $"nwcio_{Guid.NewGuid():N}.bcfzip");
        string matrixPath = Path.Combine(Path.GetTempPath(), $"nwcio_{Guid.NewGuid():N}.bcfzip");
        try
        {
            assembly.ExportClashBcf(assemblyPath);
            matrix.SaveBcf(matrixPath);

            using (var fs = File.OpenRead(assemblyPath)) Assert.Equal(3, CountTopics(fs));
            using (var fs = File.OpenRead(matrixPath)) Assert.Equal(3, CountTopics(fs));
        }
        finally
        {
            File.Delete(assemblyPath);
            File.Delete(matrixPath);
        }
    }

    [Fact]
    public void Matrix_ClashesAndJson_IncludeGroupedClashes()
    {
        var cell = new NwcClashMatrixCell("A", "B") { ExecutedTest = CreateGroupedTest() };
        var matrix = new NwcClashMatrix("Matrix");
        matrix.Cells.Add(cell);

        Assert.Equal(5, cell.Clashes.Count);

        string path = Path.Combine(Path.GetTempPath(), $"nwcio_{Guid.NewGuid():N}.json");
        try
        {
            matrix.SaveJson(path);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var written = json.RootElement.EnumerateObject()
                .Select(p => p.Value)
                .Where(v => v.ValueKind == System.Text.Json.JsonValueKind.Array)
                .SelectMany(a => a.EnumerateArray())
                .Single(c => c.TryGetProperty("clashesCount", out _));
            Assert.Equal(5, written.GetProperty("clashesCount").GetInt32());
            Assert.Equal(5, written.GetProperty("clashes").GetArrayLength());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static NwcClashResult CreateClash(
        string name,
        Vector3d point,
        double distance,
        string item1Name = "Element A",
        string item2Name = "Element B",
        string guid1 = "1234567890123456789012",
        string guid2 = "9876543210987654321098",
        string item1Layer = "Layer1",
        string item2Layer = "Layer2")
    {
        return new NwcClashResult(
            name: name,
            item1: new NwcClashObject
            {
                Name = item1Name,
                Path = $"Root/Layer1/{item1Name}",
                IfcGuid = guid1,
                Layer = item1Layer,
            },
            item2: new NwcClashObject
            {
                Name = item2Name,
                Path = $"Root/Layer2/{item2Name}",
                IfcGuid = guid2,
                Layer = item2Layer,
            },
            clashPoint: point,
            distance: distance,
            status: NwcClashStatus.Active
        );
    }

    [Fact]
    public void Cli_ClashGrouping_Succeeds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nwc_cli_clash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string nwcPath = Path.Combine(tempDir, "input.nwc");
            string jsonPath = Path.Combine(tempDir, "output.json");
            string clashXmlPath = Path.Combine(tempDir, "clashes.xml");

            var meshA = new NwcMesh
            {
                Id = 1,
                Name = "Beam1",
                Vertices = [new(0, 0, 0), new(2, 0, 0), new(0, 2, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(0, 0, 0), new(2, 2, 0)),
            };
            var meshB = new NwcMesh
            {
                Id = 2,
                Name = "Pipe1",
                Vertices = [new(0.5, 0.5, -1), new(0.5, 0.5, 1), new(1, 1, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(0.5, 0.5, -1), new(1, 1, 1)),
            };

            var doc = NwcDocument.Create(meshes: [meshA, meshB]);
            doc.Save(nwcPath);

            int exitCode = NwcIO.Cli.Program.Main([
                nwcPath,
                jsonPath,
                "--clash-xml", clashXmlPath,
                "--clash-group", "proximity",
                "--clash-radius", "5.0",
            ]);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(clashXmlPath));
            string xml = File.ReadAllText(clashXmlPath);
            Assert.Contains("<?xml", xml, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
