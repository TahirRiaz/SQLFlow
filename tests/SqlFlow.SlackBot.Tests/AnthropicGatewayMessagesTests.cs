using System.Text.Json;
using Anthropic.Models.Beta.Messages;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using SqlFlow.Assistant;
using Xunit;

namespace SqlFlow.SlackBot.Tests;

/// <summary>
/// The messages the Anthropic gateway sends, read as the Messages API reads them: each one's role and content as the
/// SDK serializes it. The SDK gives every role a type of its own (a user turn is a user message param, with no role to
/// set), so these hold that the transcript still goes out as alternating user and assistant turns, with the question
/// and its images last.
/// </summary>
public class AnthropicGatewayMessagesTests
{
    [Fact]
    public void The_transcript_goes_as_user_and_assistant_turns_with_the_question_last()
    {
        ConversationTurn[] turns =
        [
            new(FromAssistant: true, "A greeting the API must not see first"),
            new(FromAssistant: false, "How many flows failed?"),
            new(FromAssistant: true, "Three."),
            new(FromAssistant: false, "   "),
        ];

        var messages = AnthropicGateway.BuildMessages(turns, "Which ones?", [], maxReplayMessages: 10, NullLogger.Instance);

        Assert.Equal(
            [("user", "How many flows failed?"), ("assistant", "Three."), ("user", "Which ones?")],
            messages.Select(message => (Role(message), Text(message))).ToArray());
    }

    [Fact]
    public void Only_the_last_turns_the_settings_allow_are_replayed()
    {
        ConversationTurn[] turns =
        [
            new(FromAssistant: false, "First question"),
            new(FromAssistant: true, "First answer"),
            new(FromAssistant: false, "Second question"),
            new(FromAssistant: true, "Second answer"),
        ];

        var messages = AnthropicGateway.BuildMessages(turns, "Third question", [], maxReplayMessages: 2, NullLogger.Instance);

        Assert.Equal(
            [("user", "Second question"), ("assistant", "Second answer"), ("user", "Third question")],
            messages.Select(message => (Role(message), Text(message))).ToArray());
    }

    [Fact]
    public void A_question_with_an_image_goes_as_a_text_block_then_the_image_and_a_malformed_attachment_is_left_out()
    {
        var messages = AnthropicGateway.BuildMessages(
            [],
            "What does this chart show?",
            ["data:image/png;base64,aGVsbG8=", "not a data uri"],
            maxReplayMessages: 10,
            NullLogger.Instance);

        var question = Assert.Single(messages);
        Assert.Equal("user", Role(question));
        var blocks = Serialized(question).GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(2, blocks.Length);
        Assert.Equal("text", blocks[0].GetProperty("type").GetString());
        Assert.Equal("What does this chart show?", blocks[0].GetProperty("text").GetString());
        Assert.Equal("image", blocks[1].GetProperty("type").GetString());
        var source = blocks[1].GetProperty("source");
        Assert.Equal("base64", source.GetProperty("type").GetString());
        Assert.Equal("image/png", source.GetProperty("media_type").GetString());
        Assert.Equal("aGVsbG8=", source.GetProperty("data").GetString());
    }

    [Fact]
    public void A_user_message_param_outside_the_beta_goes_with_the_user_role()
    {
        // QuestionExpander and QuestionGenerator send their prompt as one user message of this type.
        MessageParam message = new UserMessageParam { Content = "Which flows failed today?" };

        var serialized = JsonSerializer.SerializeToElement(message);

        Assert.Equal("user", serialized.GetProperty("role").GetString());
        Assert.Equal("Which flows failed today?", serialized.GetProperty("content").GetString());
    }

    private static JsonElement Serialized(BetaMessageParam message) => JsonSerializer.SerializeToElement(message);

    private static string? Role(BetaMessageParam message) => Serialized(message).GetProperty("role").GetString();

    private static string? Text(BetaMessageParam message) => Serialized(message).GetProperty("content").GetString();
}
