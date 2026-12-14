using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace ManagedCode.FreeHand.Tests;

public sealed class PerformanceTests
{
    // Run this scenario alone in Release for comparable process-wide GC and latency measurements.
    [Test]
    public async Task CachedConversationKeepsOneProviderCallPerStepAsync()
    {
        const int warmup = 4;
        const int steps = 32;
        await using var host = await ModelHost.StartAsync(s =>
        {
            for (var i = 0; i < (steps + warmup) * 2; i++) s.Responds("received");
        });
        using var native = host.OpenAI();
        using var client = new FreeHandChatClient(host.OpenAI(), ModelHost.Settings());
        var history = Enumerable.Range(0, 100).Select(i =>
            new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"Order {i}. {new string('a', 100)}")).ToList();
        history.Add(new(ChatRole.User, "Verify the order."));
        var settings = new ChatOptions { Instructions = "Check the order details." };

        await MeasureAsync(native, "MEAI");
        await MeasureAsync(client, "FreeHand");
        await Assert.That(host.Requests.Count).IsEqualTo((steps + warmup) * 2);
        await Assert.That(client.Usage.Requests).IsEqualTo(steps + warmup);
        await Assert.That(client.Usage.CachedInput).IsGreaterThan(0);
        await Assert.That(history.Count).IsEqualTo(101);

        async Task MeasureAsync(IChatClient model, string name)
        {
            for (var i = 0; i < warmup; i++) await model.GetResponseAsync(history, settings);
            var samples = new double[steps];
            var allocated = GC.GetTotalAllocatedBytes(true);
            var collections = GC.CollectionCount(0);
            for (var i = 0; i < samples.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var result = await model.GetResponseAsync(history, settings);
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (result.Text != "received") throw new InvalidOperationException("Unexpected response.");
            }
            allocated = (GC.GetTotalAllocatedBytes(true) - allocated) / steps;
            Array.Sort(samples);
            Console.WriteLine(FormattableString.Invariant(
                $"{name} HTTP | p50 {samples[steps / 2]:F3} ms | p95 {samples[(int)(steps * .95)]:F3} ms | {allocated} B/request (process) | Gen0 {GC.CollectionCount(0) - collections}"));
        }
    }
}
