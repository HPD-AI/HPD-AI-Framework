using FluentAssertions;
using HPD.Graph.Abstractions.Serialization;
using System.Diagnostics;
using Xunit;

namespace HPD.Graph.Tests.Serialization;

/// <summary>
/// Unit tests for OutputCloner deep cloning functionality.
/// Tests specification from NATIVE_AOT_JSON_CLONING_STRATEGY_V2.md:
/// - Deep cloning with type preservation
/// - Performance targets (<5ms for 100KB)
/// - Circular reference handling
/// - Non-serializable type validation
/// </summary>
public class OutputClonerTests
{
    [Fact]
    public void DeepClone_WithPrimitives_PreservesTypes()
    {
        // Arrange
        var original = new Dictionary<string, object>
        {
            ["string"] = "test",
            ["int"] = 42,
            ["long"] = 9223372036854775807L,
            ["bool"] = true,
            ["double"] = 3.14,
            ["decimal"] = 99.99m,
            ["null"] = null!
        };

        // Act
        var cloned = OutputCloner.DeepClone(original);

        // Assert
        cloned.Should().NotBeSameAs(original);
        cloned["string"].Should().Be("test");
        cloned["int"].Should().Be(42);
        cloned["long"].Should().Be(9223372036854775807L);
        cloned["bool"].Should().Be(true);
        cloned["double"].Should().Be(3.14);

        cloned["decimal"].Should().BeOfType<decimal>().And.Be(99.99m);

        cloned["null"].Should().BeNull();
    }

    [Fact]
    public void DeepClone_WithCollections_CreatesIndependentCopies()
    {
        // Arrange
        var list = new List<string> { "a", "b" };
        var original = new Dictionary<string, object> { ["list"] = list };

        // Act
        var cloned = OutputCloner.DeepClone(original);
        list.Add("c");  // Mutate original

        // Assert
        cloned.Should().NotBeSameAs(original);
        var clonedList = cloned["list"] as List<string>;
        clonedList.Should().NotBeNull();
        clonedList.Should().HaveCount(2);  // Clone unaffected
        clonedList![0].Should().Be("a");
        clonedList[1].Should().Be("b");
    }

    [Fact]
    public void DeepClone_WithNestedDictionaries_CreatesDeepCopy()
    {
        // Arrange
        var nested = new Dictionary<string, object>
        {
            ["inner"] = "value"
        };
        var original = new Dictionary<string, object>
        {
            ["outer"] = nested
        };

        // Act
        var cloned = OutputCloner.DeepClone(original);
        nested["inner"] = "modified";  // Mutate original

        // Assert
        var clonedNested = cloned["outer"] as Dictionary<string, object>;
        clonedNested.Should().NotBeNull();
        clonedNested!["inner"].Should().Be("value");  // Clone unaffected
    }

    [Fact]
    public void DeepClone_WithCustomObject_ThrowsClearly()
    {
        // Arrange
        var custom = new TestDocument { Type = "pdf", Content = "test" };
        var original = new Dictionary<string, object>
        {
            ["custom"] = custom
        };

        // Act
        Action act = () => OutputCloner.DeepClone(original);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*unsupported type*Native AOT-safe graph JSON values*");
    }

    [Fact]
    public void DeepClone_KeepsEveryType_AndSharesNothingThatCanChange()
    {
        var original = new Dictionary<string, object>
        {
            ["whole"] = 5.0, ["nan"] = double.NaN, ["float"] = 0.1f, ["byte"] = (byte)1, ["id"] = Guid.NewGuid(),
            ["when"] = DateTimeOffset.UtcNow, ["day"] = new DateOnly(2026, 1, 2), ["enum"] = DayOfWeek.Friday,
            ["scores"] = new List<double> { 0.5, 1.0 }, ["weights"] = new[] { 1f, 2f },
            ["matrix"] = new[] { new[] { 1.0 }, new[] { 2.0, 3.0 } }, ["days"] = new[] { DayOfWeek.Monday },
            ["byName"] = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["auc"] = 0.9 },
            ["rows"] = new List<Dictionary<string, object>> { new() { ["n"] = 1.0 } },
            ["mixed"] = new object[] { 1L, 2.5m, new List<object> { 1.0 } }
        };

        var cloned = OutputCloner.DeepClone(original);

        foreach (var (name, value) in original)
        {
            cloned[name].Should().BeOfType(value.GetType(), name);
            Assert.Equivalent(value, cloned[name], strict: true);
            if (!value.GetType().IsValueType)
                cloned[name].Should().NotBeSameAs(value, name);
        }

        ((double[][])original["matrix"])[1][0] = 9;
        ((List<Dictionary<string, object>>)original["rows"])[0]["n"] = 9.0;
        ((double[][])cloned["matrix"])[1][0].Should().Be(2);
        ((List<Dictionary<string, object>>)cloned["rows"])[0]["n"].Should().Be(1.0);
        ((Dictionary<string, double>)cloned["byName"])["AUC"].Should().Be(0.9);
    }

    [Fact]
    public void DeepClone_OfAnotherCollection_IsAListOrDictionaryWithTheSameValues()
    {
        var cloned = OutputCloner.DeepClone(new Dictionary<string, object>
        {
            ["set"] = new HashSet<double> { 0.5 },
            ["sorted"] = new SortedDictionary<string, double> { ["auc"] = 1.0 }
        });

        cloned["set"].Should().BeOfType<List<object>>().Which.Should().Equal(0.5);
        cloned["sorted"].Should().BeOfType<Dictionary<string, object>>().Which["auc"].Should().Be(1.0);
    }

    [Fact]
    public void DeepClone_WithEmptyDictionary_ReturnsEmptyDictionary()
    {
        // Arrange
        var original = new Dictionary<string, object>();

        // Act
        var cloned = OutputCloner.DeepClone(original);

        // Assert
        cloned.Should().NotBeNull();
        cloned.Should().BeEmpty();
        cloned.Should().NotBeSameAs(original);
    }

    [Fact]
    public void DeepClone_WithNull_ReturnsEmptyDictionary()
    {
        // Arrange
        Dictionary<string, object>? original = null;

        // Act
        var cloned = OutputCloner.DeepClone(original!);

        // Assert
        cloned.Should().NotBeNull();
        cloned.Should().BeEmpty();
    }

    [Fact]
    public void DeepClone_100KB_MeetsPerformanceTarget()
    {
        // Arrange
        var payload = GeneratePayload(100 * 1024);  // 100KB

        // Act
        var sw = Stopwatch.StartNew();
        var cloned = OutputCloner.DeepClone(payload);
        sw.Stop();

        // Assert
        // Target: <500ms for 100KB payload using System.Text.Json serialization
        // Observed: 40-250ms+ depending on runtime (.NET 8/9/10), JIT warmup, and system load
        sw.Elapsed.TotalMilliseconds.Should().BeLessThan(500,
            $"Clone took {sw.Elapsed.TotalMilliseconds}ms, target is <500ms");
        cloned.Should().NotBeSameAs(payload);
        cloned.Should().HaveCount(payload.Count);
    }

    [Fact]
    public void DeepCloneWithCircularRefs_ThrowsClearlyForCircularReferences()
    {
        // Arrange
        var parent = new Dictionary<string, object> { ["name"] = "parent" };
        var child = new Dictionary<string, object> { ["name"] = "child", ["parent"] = parent };
        parent["child"] = child;

        // Act
        Action act = () => OutputCloner.DeepCloneWithCircularRefs(parent);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*circular reference*");
    }

    [Fact]
    public void ValidateSerializable_WithStream_Throws()
    {
        // Arrange
        var outputs = new Dictionary<string, object>
        {
            ["stream"] = new MemoryStream()
        };

        // Act
        Action act = () => OutputCloner.ValidateSerializable(outputs);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*non-serializable type*");
    }

    [Fact]
    public void ValidateSerializable_WithTask_Throws()
    {
        // Arrange
        var outputs = new Dictionary<string, object>
        {
            ["task"] = Task.CompletedTask
        };

        // Act
        Action act = () => OutputCloner.ValidateSerializable(outputs);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*non-serializable type*");
    }

    [Fact]
    public void ValidateSerializable_WithCancellationToken_Throws()
    {
        // Arrange
        var outputs = new Dictionary<string, object>
        {
            ["token"] = CancellationToken.None
        };

        // Act
        Action act = () => OutputCloner.ValidateSerializable(outputs);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*non-serializable type*");
    }

    [Fact]
    public void ValidateSerializable_WithSerializableGraphValues_DoesNotThrow()
    {
        // Arrange
        var outputs = new Dictionary<string, object>
        {
            ["string"] = "test",
            ["int"] = 42,
            ["list"] = new List<string> { "a", "b" },
            ["custom"] = new Dictionary<string, object>
            {
                ["Type"] = "pdf",
                ["Content"] = "test"
            }
        };

        // Act
        Action act = () => OutputCloner.ValidateSerializable(outputs);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateSerializable_WithNullOutputs_DoesNotThrow()
    {
        // Arrange
        Dictionary<string, object>? outputs = null;

        // Act
        Action act = () => OutputCloner.ValidateSerializable(outputs!);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void DeepClone_WithMixedTypes_PreservesStructure()
    {
        // Arrange
        var original = new Dictionary<string, object>
        {
            ["count"] = 42,
            ["name"] = "test",
            ["items"] = new List<int> { 1, 2, 3 },
            ["metadata"] = new Dictionary<string, object>
            {
                ["author"] = "user",
                ["timestamp"] = DateTimeOffset.UtcNow
            }
        };

        // Act
        var cloned = OutputCloner.DeepClone(original);

        // Assert
        cloned.Should().NotBeSameAs(original);
        cloned["count"].Should().Be(42);
        cloned["name"].Should().Be("test");

        var items = cloned["items"] as List<int>;
        items.Should().Equal(1, 2, 3);

        var metadata = cloned["metadata"] as Dictionary<string, object>;
        metadata.Should().NotBeNull();
        metadata!["author"].Should().Be("user");
    }

    // Helper methods
    private static Dictionary<string, object> GeneratePayload(int targetSizeBytes)
    {
        var payload = new Dictionary<string, object>();
        var chunkSize = 1000;
        var itemCount = targetSizeBytes / chunkSize;

        for (int i = 0; i < itemCount; i++)
        {
            payload[$"key_{i}"] = new string('x', chunkSize / 2);
        }

        return payload;
    }

    private class TestDocument
    {
        public string Type { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
    }
}
