using JobRadar.Core.Profiles;

namespace JobRadar.Tests.Profiles;

public sealed class StrongestTermsTests
{
    [Fact]
    public void Only_the_items_worth_the_most_points_count()
    {
        var stack = new StackSettings([
            new StackItem("Example#", ["Example Sharp"]) { Points = 12 },
            new StackItem("Example Server", []) { Points = 12 },
            new StackItem("OtherDb", ["Odb"]) { Points = 8 },
            new StackItem("Backend", []),
        ]);
        Assert.Equal(["Example#", "Example Sharp", "Example Server"], stack.StrongestTerms());
    }

    [Fact]
    public void With_no_points_every_item_counts() =>
        Assert.Equal(["Go", "golang", "Kubernetes"],
            new StackSettings([new StackItem("Go", ["golang", " "]), new StackItem("Kubernetes", [])]).StrongestTerms());

    [Fact]
    public void An_empty_stack_has_none() => Assert.Empty(StackSettings.Default.StrongestTerms());
}
