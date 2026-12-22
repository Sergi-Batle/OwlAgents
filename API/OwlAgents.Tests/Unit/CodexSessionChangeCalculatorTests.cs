using OwlAgents.Contracts.Codex;
using OwlAgents.Core.Services.Codex;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class CodexSessionChangeCalculatorTests
{
    [Fact]
    public void MissingCursor_ResetsAndReturnsFullReplacement()
    {
        var result = CodexSessionChangeCalculator.Create(Detail(Message("1", "uno")), cursor: null);

        Assert.True(result.Reset);
        Assert.Single(result.Messages);
        Assert.Null(result.ReplaceFromMessageId);
        Assert.Empty(result.Session.Messages);
        Assert.False(string.IsNullOrWhiteSpace(result.Cursor));
    }

    [Fact]
    public void MatchingPrefix_AppendsOnlyNewMessages()
    {
        var initial = Detail(Message("1", "uno"));
        var cursor = CodexSessionChangeCalculator.Create(initial, null).Cursor;

        var result = CodexSessionChangeCalculator.Create(
            Detail(Message("1", "uno"), Message("2", "dos")), cursor);

        Assert.False(result.Reset);
        Assert.Null(result.ReplaceFromMessageId);
        var appended = Assert.Single(result.Messages);
        Assert.Equal("2", appended.Id);
    }

    [Fact]
    public void ChangedPreviouslySeenMessage_ReplacesTheHistory()
    {
        var cursor = CodexSessionChangeCalculator.Create(Detail(Message("1", "parcial")), null).Cursor;

        var result = CodexSessionChangeCalculator.Create(Detail(Message("1", "completo")), cursor);

        Assert.False(result.Reset);
        Assert.Equal("1", result.ReplaceFromMessageId);
        Assert.Equal("completo", Assert.Single(result.Messages).Text);
    }

    [Fact]
    public void MatchingCursorWithoutChanges_ReturnsNoMessageDelta()
    {
        var detail = Detail(Message("1", "uno"));
        var cursor = CodexSessionChangeCalculator.Create(detail, null).Cursor;

        var result = CodexSessionChangeCalculator.Create(detail, cursor);

        Assert.False(result.Reset);
        Assert.Empty(result.Messages);
        Assert.Null(result.ReplaceFromMessageId);
    }

    [Fact]
    public void InvalidCursor_ResetsInsteadOfTrustingClientState()
    {
        var result = CodexSessionChangeCalculator.Create(Detail(Message("1", "uno")), "not-a-cursor");

        Assert.True(result.Reset);
        Assert.Single(result.Messages);
    }

    [Fact]
    public void CursorBeyondCurrentHistory_ResetsInsteadOfAppendingAnInvalidTail()
    {
        var cursor = CodexSessionChangeCalculator.Create(
            Detail(Message("1", "uno"), Message("2", "dos")), null).Cursor;

        var result = CodexSessionChangeCalculator.Create(Detail(Message("1", "uno")), cursor);

        Assert.True(result.Reset);
        Assert.Equal("1", Assert.Single(result.Messages).Id);
    }

    [Fact]
    public void UnchangedMessages_StillExposeCurrentSessionMetadata()
    {
        var cursor = CodexSessionChangeCalculator.Create(Detail(Message("1", "uno")), null).Cursor;
        var updated = Detail(Message("1", "uno"));
        updated.Status = "idle";

        var result = CodexSessionChangeCalculator.Create(updated, cursor);

        Assert.Empty(result.Messages);
        Assert.Null(result.ReplaceFromMessageId);
        Assert.Equal("idle", result.Session.Status);
        Assert.Empty(result.Session.Messages);
    }

    [Fact]
    public void ReorderedSeenMessages_RequestsFullReset()
    {
        var cursor = CodexSessionChangeCalculator.Create(
            Detail(Message("1", "uno"), Message("2", "dos")), null).Cursor;

        var result = CodexSessionChangeCalculator.Create(
            Detail(Message("2", "dos"), Message("1", "uno")), cursor);

        Assert.True(result.Reset);
        Assert.Equal(["2", "1"], result.Messages.Select(message => message.Id));
    }

    [Fact]
    public void ExpandedLastMessage_ReplacesFromItsIdentifierAndIncludesNewTail()
    {
        var cursor = CodexSessionChangeCalculator.Create(
            Detail(Message("1", "parcial")), null).Cursor;

        var result = CodexSessionChangeCalculator.Create(
            Detail(Message("1", "completo"), Message("2", "siguiente")), cursor);

        Assert.False(result.Reset);
        Assert.Equal("1", result.ReplaceFromMessageId);
        Assert.Equal(["1", "2"], result.Messages.Select(message => message.Id));
    }

    private static CodexSessionDetailData Detail(params CodexChatMessageData[] messages) => new()
    {
        ThreadId = "thread-1",
        Name = "Prueba",
        Preview = "preview",
        Cwd = @"C:\repo",
        Status = "active",
        Messages = messages.ToList()
    };

    private static CodexChatMessageData Message(string id, string text) => new()
    {
        Id = id,
        Role = "agent",
        Text = text
    };
}
