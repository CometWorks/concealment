using System.Diagnostics;
using Concealment.Accounting;

int checks = 0;
void Check(bool ok, string what)
{
    checks++;
    if (!ok) throw new Exception("FAILED " + what);
}

// What the recording did before: one search for each pair of blocks, as the game's.
static bool Reachable(Node from, Node to, bool large = false, Func<Node, bool> passes = null)
{
    var seen = new HashSet<Node> { from };
    var queue = new Queue<Node>(seen);
    while (queue.TryDequeue(out var node))
    {
        if (node == to) return true;
        foreach (var (next, wide) in node.Lines)
            if ((wide || !large) && (passes == null || passes(next)) && seen.Add(next)) queue.Enqueue(next);
    }
    return false;
}

int oneWay = 0, several = 0, blocked = 0;
for (int seed = 0; seed < 3000; seed++)
{
    var random = new Random(seed);
    var nodes = Enumerable.Range(0, random.Next(1, 40)).Select(_ => new Node(random.Next(1, 1000000)) { Closed = random.Next(6) == 0 }).ToArray();
    double directed = random.Next(4) * 0.3;
    for (int i = random.Next(0, nodes.Length * 2); i > 0; i--)
    {
        Node a = nodes[random.Next(nodes.Length)], b = nodes[random.Next(nodes.Length)];
        bool wide = random.Next(4) > 0;
        a.Lines.Add((b, wide));
        if (random.NextDouble() >= directed) b.Lines.Add((a, wide));
    }
    // The others belong to a ship that is docked but isn't part of the recording: a way through, but no id.
    var blocks = nodes.Where(_ => random.Next(5) > 0).ToArray();
    var graph = new ConveyorGraph<Node>(blocks, n => n.Lines, () => { });
    var lowest = graph.Lowest(blocks.Select(n => (n, n.Id)));
    foreach (var block in blocks)
    {
        long expected = blocks.Where(other => Reachable(block, other)).Min(other => other.Id);
        Check(lowest[graph.Number(block)] == expected, $"seed {seed}: {lowest[graph.Number(block)]} instead of {expected}");
        if (blocks.Any(other => Reachable(block, other) && !Reachable(other, block))) oneWay++;
        bool large = random.Next(2) == 0;
        var receivers = graph.Receivers(block, large, n => !n.Closed);
        var senders = graph.Senders(block, large, n => !n.Closed);
        foreach (var other in blocks)
        {
            bool receives = receivers[graph.Number(other)];
            Check(receives == Reachable(block, other, large, n => !n.Closed), $"seed {seed}: push {block.Id} to {other.Id}");
            Check(senders[graph.Number(other)] == Reachable(other, block, large, n => !n.Closed), $"seed {seed}: pull {other.Id} to {block.Id}");
            if (receives != Reachable(block, other)) blocked++;
        }
    }
    if (blocks.Select(b => lowest[graph.Number(b)]).Distinct().Count() > 1) several++;
}
Check(oneWay > 1000 && several > 1000 && blocked > 1000, $"the networks have one-way lines, several circuits and blocked ways: {oneWay}, {several}, {blocked}");

// A very large base: one search per pair would visit 50,000 blocks up to 2.5 billion times.
var all = Enumerable.Range(0, 50000).Select(i => new Node(i + 1)).ToArray();
for (int i = 1; i < all.Length; i++) { all[i].Lines.Add((all[i / 2], true)); all[i / 2].Lines.Add((all[i], true)); }
int asked = 0, steps = 0;
var clock = Stopwatch.StartNew();
var big = new ConveyorGraph<Node>(all, n => { asked++; return n.Lines; }, () => steps++);
Check(big.Lowest(all.Select(n => (n, n.Id))).All(id => id == 1), "the large base is one circuit");
Console.WriteLine($"{all.Length} blocks in {clock.Elapsed.TotalMilliseconds:F0} ms");
Check(asked == all.Length && steps == 2 * all.Length, $"each block is asked once: {asked}, {steps}");

// A recording keeps the result of each search.
long memory = GC.GetAllocatedBytesForCurrentThread();
var kept = Enumerable.Range(0, 100).Select(i => big.Senders(all[i], false, _ => true)).ToArray();
Console.WriteLine($"100 searches in {clock.Elapsed.TotalMilliseconds:F0} ms, {(GC.GetAllocatedBytesForCurrentThread() - memory) / 100} bytes each while searching");
Check(kept.Sum(k => (k.Length + 7) / 8) < 1000000, "100 results take less than 1 MB");

Check(big.Found(kept[0], all[1]) && !big.Found(kept[0], new Node(1)), "a block that was just removed is not found");

int left = 1000;
try
{
    _ = new ConveyorGraph<Node>(all, n => n.Lines, () => { if (--left < 0) throw new TimeoutException(); });
    Check(false, "the time limit ends the search");
}
catch (TimeoutException) { Check(left == -1, "the time limit ends the search at once"); }

// Units that go offline in the same frame share the limit, and a small one is still recorded after a very large one.
var time = new RecordingTime();
Check(time.Left(1, 5) == 5, "the first unit of a frame has the whole limit");
Check(time.MostLeft(5), "one that had the whole limit is too slow");
time.Spend(3);
Check(!time.MostLeft(5), "one that had only the rest is tried again");
Check(time.Left(1, 5) == 2, "the next one has what is left");
time.Spend(3);
Check(time.Left(1, 5) == RecordingTime.Least, "a small base still has time");
Check(time.Left(2, 5) == 5, "the next frame starts anew");
Check(time.Left(2, 0.01) == 0.01, "a shorter limit holds");
Check(time.MostLeft(0.01), "also with a short limit");
Console.WriteLine($"PASS {checks} checks");

sealed class Node(long id)
{
    public readonly long Id = id;
    public bool Closed;
    public readonly List<(Node, bool)> Lines = [];
}
