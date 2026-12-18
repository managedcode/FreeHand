using System.Text.Json;
using ManagedCode.FreeHand.AgentFramework;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

#pragma warning disable MAAI001
public sealed class WorkflowTests
{
    private static FreeHandParticipant Member(IChatClient model, string id, FreeHandOptions? settings = null)
    {
        var harness = AgentTests.Harness();
        harness.Id = id;
        harness.Name = id;
        harness.Description = $"Ask {id} to verify the terms.";
        harness.ChatOptions!.Instructions = $"Private role for {id}";
        return new(model, harness, settings ?? ModelHost.Settings());
    }

    private static async Task<string> RunAsync(Workflow workflow, string task)
    {
        var agent = workflow.AsAIAgent(executionEnvironment: InProcessExecution.Concurrent, includeExceptionDetails: true);
        var session = await agent.CreateSessionAsync();
        var result = await agent.RunAsync(task, session);
        var errors = result.Messages.SelectMany(message => message.Contents).OfType<ErrorContent>();
        await Assert.That(string.Join(" ", errors.Select(e => e.Message))).IsEmpty();
        return result.Text;
    }

    [Test]
    public async Task SequentialOnlyPassesTheFirstAgentsAnswerAsync()
    {
        await using var a = await ModelHost.StartAsync(s => s.Responds("public-finding"));
        await using var b = await ModelHost.StartAsync(s => s.Responds("verified-finding"));
        using var analyst = a.OpenAI();
        using var reviewer = b.OpenAI();
        var template = ModelHost.Settings() with { WrapUpFraction = .9m };
        var team = new FreeHandTeam(2, [Member(analyst, "analyst", template), Member(reviewer, "reviewer", template)]);
        var answer = await RunAsync(team.Sequential().Build(), "sensitive-source");
        await Assert.That(answer).Contains("verified-finding");
        var first = a.Requests.Single();
        var second = b.Requests.Single();
        await Assert.That(first).Contains("sensitive-source");
        await Assert.That(second).Contains("public-finding");
        await Assert.That(second).DoesNotContain("sensitive-source");
        await Assert.That(second).DoesNotContain("Private role for analyst");
        await Assert.That(second).Contains(FreeHandInstructions.WrapUp.Trim());
        await Assert.That(first).DoesNotContain(FreeHandInstructions.WrapUp.Trim());
        static string CacheKey(string request) =>
            JsonSerializer.Deserialize<JsonElement>(request).GetProperty("prompt_cache_key").GetString()!;
        await Assert.That(CacheKey(first)).IsNotEqualTo(CacheKey(second));
        await Assert.That(team.Budget.Used).IsEqualTo(2);
        await Assert.That(template.SharedRequests).IsNull();
    }

    [Test]
    public async Task ConcurrentKeepsInputsIndependentAndReturnsBothAnswersAsync()
    {
        await using var a = await ModelHost.StartAsync(s => s.Responds("first-result"));
        await using var b = await ModelHost.StartAsync(s => s.Responds("second-result"));
        using var first = a.OpenAI();
        using var second = b.OpenAI();
        var team = new FreeHandTeam(2, [Member(first, "buyer"), Member(second, "seller")]);
        var answer = await RunAsync(team.Concurrent().Build(), "compare-prices");
        await Assert.That(answer).Contains("first-result");
        await Assert.That(answer).Contains("second-result");
        await Assert.That(a.Requests.Single()).Contains("compare-prices");
        await Assert.That(b.Requests.Single()).Contains("compare-prices");
        await Assert.That(a.Requests.Single()).DoesNotContain("second-result");
        await Assert.That(b.Requests.Single()).DoesNotContain("first-result");
        await Assert.That(team.Budget.Used).IsEqualTo(2);
    }

    [Test]
    public async Task NativeHandoffTransfersOnlyToTheSelectedRecipientAsync()
    {
        const string transfer = HandoffWorkflowBuilder.FunctionPrefix + "1";
        await using var a = await ModelHost.StartAsync(s => s.CallsTool(transfer,
            """{"reasonForHandoff":"Requires a price check"}""", "call_transfer"));
        await using var b = await ModelHost.StartAsync(s => s.Responds("priced-by-specialist"));
        await using var c = await ModelHost.StartAsync(s => s.Responds("unreachable"));
        using var lead = a.OpenAI();
        using var pricing = b.OpenAI();
        using var sales = c.OpenAI();
        var team = new FreeHandTeam(3, [Member(lead, "lead"), Member(pricing, "pricing"), Member(sales, "sales")]);
        var answer = await RunAsync(team.Handoff("lead", "pricing").Build(), "review-discount");
        await Assert.That(answer).Contains("priced-by-specialist");
        await Assert.That(a.Requests.Single()).Contains(transfer);
        await Assert.That(a.Requests.Single()).DoesNotContain("Ask sales");
        await Assert.That(b.Requests.Single()).Contains("review-discount");
        await Assert.That(b.Requests.Single()).DoesNotContain("call_transfer");
        await Assert.That(c.Requests.Count).IsEqualTo(0);
        await Assert.That(team.Budget.Used).IsEqualTo(2);
    }

    [Test]
    public async Task GroupChatSharesFindingsAndTerminatesAfterTwoTurnsAsync()
    {
        await using var a = await ModelHost.StartAsync(s => s.Responds("first-review"));
        await using var b = await ModelHost.StartAsync(s => s.Responds("second-review"));
        using var first = a.OpenAI();
        using var second = b.OpenAI();
        var team = new FreeHandTeam(4, [Member(first, "reader"), Member(second, "editor")]);
        var answer = await RunAsync(team.GroupChat(2).Build(), "review-copy");
        await Assert.That(answer).Contains("second-review");
        await Assert.That(a.Requests.Single()).Contains("review-copy");
        await Assert.That(b.Requests.Single()).Contains("first-review");
        await Assert.That(team.Budget.Used).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MagenticPlansDelegatesAndSynthesizesWithTheSameAllowanceAsync(bool reviewPlan)
    {
        static string Progress(bool done) => JsonSerializer.Serialize(new
        {
            is_request_satisfied = new { answer = done, reason = "Check the evidence" },
            is_in_loop = new { answer = false, reason = "New information" },
            is_progress_being_made = new { answer = true, reason = "Reviewing" },
            next_speaker = new { answer = "analyst", reason = "Market expertise" },
            instruction_or_question = new { answer = "verify-term", reason = "Check conditions" }
        });
        await using var a = await ModelHost.StartAsync(s => s.Responds("facts").Responds("plan")
            .Responds(Progress(false)).Responds(Progress(true)).Responds("synthesized-price"));
        await using var b = await ModelHost.StartAsync(s => s.Responds("term-requires-prepayment"));
        using var manager = a.OpenAI();
        using var analyst = b.OpenAI();
        var team = new FreeHandTeam(6, [Member(manager, "manager"), Member(analyst, "analyst")]);
        var builder = team.Magentic("manager", 3);
        if (!reviewPlan) builder.RequirePlanSignoff(false);
        var agent = builder.Build().AsAIAgent(executionEnvironment: InProcessExecution.Concurrent,
            includeExceptionDetails: true, includeWorkflowOutputsInResponse: true);
        var session = await agent.CreateSessionAsync();
        var result = await agent.RunAsync("check-price", session);
        if (reviewPlan)
        {
            var review = result.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
            await Assert.That(a.Requests.Count).IsEqualTo(2);
            await Assert.That(b.Requests.Count).IsEqualTo(0);
            await Assert.That(team.Budget.Used).IsEqualTo(2);
            var approval = new FunctionResultContent(review.CallId, new MagenticPlanReviewResponse([]));
            result = await agent.RunAsync(new ChatMessage(ChatRole.Tool, [approval]), session);
        }
        var errors = result.Messages.SelectMany(message => message.Contents).OfType<ErrorContent>();
        await Assert.That(string.Join(" ", errors.Select(e => e.Message))).IsEmpty();
        await Assert.That(result.Text).Contains("synthesized-price");
        await Assert.That(b.Requests.Single()).Contains("verify-term");
        await Assert.That(a.Requests.Count).IsEqualTo(5);
        await Assert.That(a.Requests[^1]).Contains("term-requires-prepayment");
        await Assert.That(team.Budget.Used).IsEqualTo(6);
    }

    [Test]
    public async Task ConcurrentMembersCannotMultiplyTheTeamRequestLimitAsync()
    {
        await using var a = await ModelHost.StartAsync(s => s.Responds("approved"));
        await using var b = await ModelHost.StartAsync(s => s.Responds("approved"));
        using var first = a.OpenAI();
        using var second = b.OpenAI();
        var team = new FreeHandTeam(1, [Member(first, "first"), Member(second, "second")]);
        static async Task<bool> SendAsync(AIAgent agent)
        {
            try
            {
                return (await agent.RunAsync("check", await agent.CreateSessionAsync())).Text.Contains("approved");
            }
            catch (FreeHandLimitException e) when (e.Limit == RunLimit.Requests)
            {
                return false;
            }
        }
        var results = await Task.WhenAll(SendAsync(team["first"]), SendAsync(team["second"]));
        await Assert.That(results.Count(ok => ok)).IsEqualTo(1);
        await Assert.That(a.Requests.Count + b.Requests.Count).IsEqualTo(1);
        await Assert.That(team.Budget.Used).IsEqualTo(1);
    }
}
#pragma warning restore MAAI001
