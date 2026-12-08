using System.Linq;
using Xunit;

namespace BossRule.Tests;

public class ReportTransferTests {
    [Fact]
    public void Reports_reassemble_across_reordering_and_duplicate_parts() {
        var parts = new ReportParts(2);
        var first = Enumerable.Repeat((byte)4, ReportParts.Size).ToArray();
        byte[] last = [7, 8];
        Assert.Null(parts.Add(1, 2, last));
        Assert.Null(parts.Add(1, 2, last));
        Assert.Null(parts.Add(0, 3, first));
        Assert.Equal(first.Concat(last).ToArray(), parts.Add(0, 2, first));
    }

    [Fact]
    public void Only_mark_participants_can_send_each_part_once() {
        var window = new ReportWindow([1, 2]);
        Assert.False(window.Accept(3, 0, 1, 10));
        Assert.True(window.Accept(1, 0, 1, 10));
        Assert.False(window.Accept(1, 0, 1, 10));
        Assert.True(window.Accept(2, 0, 2, ReportParts.Size));
        window.Players.Remove(2);
        Assert.False(window.Accept(2, 1, 2, 12));
    }

    [Theory]
    [InlineData(0, 0, 5)]
    [InlineData(1, 1, 20)]
    [InlineData(0, 129, 600)]
    [InlineData(0, 2, 599)]
    [InlineData(0, 1, 601)]
    public void Rejects_invalid_part_shapes(int index, int count, int bytes) =>
        Assert.False(ReportParts.Valid(index, count, bytes));
}
