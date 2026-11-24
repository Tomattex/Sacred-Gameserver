using SacredGameserver.Game;

namespace SacredGameserver.Tests;

public class ObjectRefsTests
{
    [Fact]
    public void AllocatesDistinctRefsAboveTheHeroes()
    {
        var refs = new ObjectRefs();
        var a = refs.Allocate(1, 1000)!;
        var b = refs.Allocate(2, 1000)!;
        Assert.Equal(2000, a.Concat(b).Distinct().Count());
        Assert.All(a.Concat(b), r => Assert.InRange(r, ObjectRefs.First, ObjectRefs.End - 1));
        Assert.Equal(1, refs.OwnerOf(a[0]));
        Assert.Equal(2, refs.OwnerOf(b[0]));
    }

    [Fact]
    public void ReleasedRefsAreReusedLast()
    {
        var refs = new ObjectRefs();
        var first = refs.Allocate(1, 10)!;
        Assert.Equal(10, refs.Release(1));
        var next = refs.Allocate(2, 10)!;
        Assert.Empty(first.Intersect(next));
    }

    [Fact]
    public void ClaimedRefsAreNotHandedOut()
    {
        var refs = new ObjectRefs();
        refs.Claim(3, [ObjectRefs.First, ObjectRefs.First + 1]);
        var got = refs.Allocate(1, 5)!;
        Assert.DoesNotContain(ObjectRefs.First, got);
        Assert.DoesNotContain(ObjectRefs.First + 1, got);
    }

    [Fact]
    public void RefusesWhenThePoolIsExhausted()
    {
        var refs = new ObjectRefs();
        Assert.NotNull(refs.Allocate(1, refs.FreeCount - 5));
        Assert.Null(refs.Allocate(2, 10));
        Assert.Equal(5, refs.FreeCount);
    }
}
