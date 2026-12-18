using ManagedCode.FreeHand.AgentFramework;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

public sealed class SharedContextTests
{
    [Test]
    public async Task ShareThenReadEvidenceInAFreshReadOnlySession()
    {
        await using var host = await ModelHost.StartAsync(s => s
            .CallsTool("shared_publish",
                """{"kind":"Handoff","summary":"Invoice checked","evidence":"ledger-12","detail":"Check payment next"}""", "call_post")
            .Responds("checkpointed")
            .CallsTool("shared_read", "{}", "call_page")
            .CallsTool("shared_unfold", """{"key":"entry-1"}""", "call_detail")
            .Responds("reviewed"));
        using var model = host.OpenAI();
        var context = new WorkContext();
        var run = ModelHost.Settings() with { SharedContext = context, AllowSharing = true };
        var first = model.AsFreeHandAgent(AgentTests.Harness(), run);
        await first.RunAsync("first-private-thread", await first.CreateSessionAsync());
        await Assert.That(context.Entry!.Kind).IsEqualTo(FindingKind.Handoff);
        var next = model.AsFreeHandAgent(AgentTests.Harness(), run with
        {
            AllowSharing = false,
            SessionScope = "next-work-session"
        });
        var (session, evidence) = await next.StartFromHandoffAsync(context, "entry-1");
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        ChatMessage[] messages = [evidence, new(ChatRole.User, "Read the outstanding work.")];
        var result = await next.RunAsync(messages, session);
        await Assert.That(result.Text).Contains("reviewed");
        await Assert.That(host.Requests[2]).Contains("Check payment next");
        await Assert.That(host.Requests[2]).DoesNotContain("first-private-thread");
        await Assert.That(host.Requests[2]).DoesNotContain("shared_publish");
        await Assert.That(host.Requests[3]).Contains("entry-1");
        await Assert.That(host.Requests[4]).Contains("ledger-12");
        await Assert.That(context.Writes).IsEqualTo(1);
        await Assert.That(context.Reads).IsEqualTo(2);
        await Assert.That(async () => await next.StartFromHandoffAsync(context, "entry-2")).Throws<UnauthorizedAccessException>();
        await Assert.That(host.Requests.Count).IsEqualTo(5);
    }

    [Test]
    public async Task WarningCannotOverrideTheRequestLimit()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("start").Responds("done"));
        using var model = host.OpenAI();
        using var client = new FreeHandChatClient(model, ModelHost.Settings() with { WrapUpFraction = 0.75m, MaxRequests = 2 });
        await client.GetResponseAsync("begin");
        await client.GetResponseAsync("finish");
        await Assert.That(host.Requests[0]).DoesNotContain(FreeHandInstructions.WrapUp.Trim());
        await Assert.That(host.Requests[1]).Contains(FreeHandInstructions.WrapUp.Trim() + "]");
        await Assert.That(async () => await client.GetResponseAsync("more")).Throws<FreeHandLimitException>();
        await Assert.That(host.Requests.Count).IsEqualTo(2);
        await Assert.That(host.Requests[0]).DoesNotContain("shared_read");
    }

    [Test]
    public async Task MissingEvidenceDoesNotPublish()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("unused"));
        using var model = host.OpenAI();
        var work = new WorkContext();
        using var client = new FreeHandChatClient(model, ModelHost.Settings() with { SharedContext = work, AllowSharing = true });
        var tool = client.Tools.OfType<AIFunction>().Single(t => t.Name == "shared_publish");
        var args = new AIFunctionArguments { ["kind"] = "Fact", ["summary"] = "confirmed" };
        await Assert.That(async () => await tool.InvokeAsync(args)).Throws<ArgumentNullException>();
        await Assert.That(work.Writes).IsEqualTo(0);
        await Assert.That(host.Requests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PublicationHonorsTheRemainingRunLimits(bool spend, bool duringWrite)
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("unused"));
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var budget = new CancellationTokenSource();
        void Exhaust()
        {
            if (spend) budget.Cancel();
            else clock.Advance(TimeSpan.FromSeconds(2));
        }
        var work = new WorkContext(duringWrite ? Exhaust : null);
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            Clock = clock,
            SharedContext = work,
            AllowSharing = true,
            CostLimitReached = budget.Token,
            TimeLimit = TimeSpan.FromSeconds(2)
        });
        var publish = client.Tools.OfType<AIFunction>().Single(t => t.Name == "shared_publish");
        var args = new AIFunctionArguments { ["kind"] = "Observation", ["summary"] = "work in progress" };
        if (!duringWrite) Exhaust();
        var error = await Assert.That(async () => await publish.InvokeAsync(args)).Throws<FreeHandLimitException>();
        await Assert.That(error?.Limit).IsEqualTo(spend ? RunLimit.Cost : RunLimit.Time);
        await Assert.That(work.Writes).IsEqualTo(0);
        await Assert.That(host.Requests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task WarningTracksTimeAndCostWithoutIncreasingTheCap(bool spend)
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("start").Responds("finish"));
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        decimal amount = 0;
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with
        {
            Clock = clock,
            TimeLimit = TimeSpan.FromSeconds(4),
            ReadCostUsd = () => amount,
            CostLimitUsd = 1m,
            WrapUpFraction = .75m
        });
        await client.GetResponseAsync("begin");
        if (spend) amount = .75m;
        else clock.Advance(TimeSpan.FromSeconds(3));
        await client.GetResponseAsync("close");
        await Assert.That(host.Requests[0]).DoesNotContain(FreeHandInstructions.WrapUp.Trim());
        await Assert.That(host.Requests[1]).Contains(FreeHandInstructions.WrapUp.Trim());
        if (spend) amount = 1m;
        else clock.Advance(TimeSpan.FromSeconds(1));
        var error = await Assert.That(async () => await client.GetResponseAsync("again")).Throws<FreeHandLimitException>();
        await Assert.That(error?.Limit).IsEqualTo(spend ? RunLimit.Cost : RunLimit.Time);
        await Assert.That(host.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task WrongKeyAndNonHandoffCannotSeedTheNextSession()
    {
        await using var host = await ModelHost.StartAsync(s => s.Responds("unused"));
        var work = new WorkContext(returnStale: true);
        await work.PublishAsync(new(FindingKind.Result, "result", "source", "detail", null), default);
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings() with { SharedContext = work });
        var next = client.AsAIAgent();
        var unfold = client.Tools.OfType<AIFunction>().Single(t => t.Name == "shared_unfold");
        var args = new AIFunctionArguments { ["key"] = "unexpected" };
        await Assert.That(async () => await unfold.InvokeAsync(args)).Throws<InvalidOperationException>();
        await Assert.That(async () => await next.StartFromHandoffAsync(work, "entry-1")).Throws<InvalidOperationException>();
        await Assert.That(host.Requests.Count).IsEqualTo(0);
    }

    private sealed class WorkContext(Action? beforeWrite = null, bool returnStale = false) : ISharedContextWriter
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public SharedEntry? Entry { get; private set; }
        private string? _detail;

        public Task<SharedEntry> PublishAsync(SharedFinding finding, CancellationToken cancellationToken)
        {
            beforeWrite?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            Writes++;
            _detail = finding.Detail;
            Entry = new("entry-1", "research", finding.Kind, finding.Summary, finding.Evidence);
            return Task.FromResult(Entry);
        }

        public Task<SharedPage> ReadAsync(string? query, string? cursor, CancellationToken cancellationToken) =>
            Task.FromResult(new SharedPage([Entry!], null));

        public Task<SharedDetail> UnfoldAsync(string key, CancellationToken cancellationToken)
        {
            if (Entry is null || (Entry.Key != key && !returnStale)) throw new UnauthorizedAccessException();
            Reads++;
            return Task.FromResult(new SharedDetail(Entry, _detail!));
        }
    }
}
