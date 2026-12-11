using VisionStudio.Api;
using VisionStudio.Api.Infrastructure;
using Xunit;

namespace VisionStudio.Api.Tests.Operations;

public sealed class OperatorHandoffNoteStoreTests
{
    [Fact]
    public async Task Create_PersistsAuthorShiftAndListsNewestFirst()
    {
        using var env = new TempWebHostEnvironment();
        var store = new OperatorHandoffNoteStore(env);

        await store.CreateAsync("line-a", "第一班：光源亮度偏低", "白班", "operator-1", default);
        await Task.Delay(5);
        await store.CreateAsync("line-a", "第二班：已更换光源", "夜班", "operator-2", default);

        var notes = await store.ListAsync("line-a", 10, default);

        Assert.Equal(2, notes.Count);
        Assert.Equal("第二班：已更换光源", notes[0].Note);
        Assert.Equal("夜班", notes[0].Shift);
        Assert.Equal("operator-2", notes[0].CreatedBy);
        Assert.Equal("line-a", notes[0].StationId);
        Assert.Equal("第一班：光源亮度偏低", notes[1].Note);
    }

    [Fact]
    public async Task List_IsStationScopedAndTreatsBlankStationAsDefault()
    {
        using var env = new TempWebHostEnvironment();
        var store = new OperatorHandoffNoteStore(env);

        await store.CreateAsync(null, "默认工位", null, "operator", default);
        await store.CreateAsync("line-b", "B 工位", null, "operator", default);

        var fallback = await store.ListAsync(null, 10, default);
        var lineB = await store.ListAsync("line-b", 10, default);

        Assert.Single(fallback);
        Assert.Equal("default", fallback[0].StationId);
        Assert.Single(lineB);
        Assert.Equal("B 工位", lineB[0].Note);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Create_RejectsBlankNote(string note)
    {
        using var env = new TempWebHostEnvironment();
        var store = new OperatorHandoffNoteStore(env);

        await Assert.ThrowsAsync<ApiValidationException>(() =>
            store.CreateAsync("line-a", note, null, "operator", default));
    }

    [Fact]
    public async Task Create_RejectsOverlongNoteAndShift()
    {
        using var env = new TempWebHostEnvironment();
        var store = new OperatorHandoffNoteStore(env);
        var longNote = new string('a', OperatorHandoffNoteStore.MaxNoteLength + 1);
        var longShift = new string('b', OperatorHandoffNoteStore.MaxShiftLength + 1);

        await Assert.ThrowsAsync<ApiValidationException>(() =>
            store.CreateAsync("line-a", longNote, null, "operator", default));
        await Assert.ThrowsAsync<ApiValidationException>(() =>
            store.CreateAsync("line-a", "ok", longShift, "operator", default));
    }
}
