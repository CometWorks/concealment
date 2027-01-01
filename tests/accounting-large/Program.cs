using System.Diagnostics;
using System.Text.Json;
using Concealment.Accounting;

// SE-3421: a made-up base with the block counts of a real one whose wake took hours: 69 producers, 458 power
// sources, 636 inventories. Its refineries and assemblers wait for ingredients that nothing brings, while other
// blocks draw from the same cargo.
const long Hour = 225000;
T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, OfflineProfile.Json), OfflineProfile.Json)!;
int checks = 0;
void Check(bool value, string why) { if (!value) throw new Exception(why); checks++; }

OfflineProfile Base(int refineries, int assemblers, int inventories, int batteries, int reactors, bool blocked)
{
    var p = new OfflineProfile { Group = 1, SunPeriodFrames = 7200 * 60 };
    string[] ores = ["Iron", "Nickel", "Cobalt", "Silver", "Gold", "Magnesium"];
    foreach (string ore in ores) { p.Items["Ore/" + ore] = new() { Volume = .37m, Mass = 1 }; p.Items["Ingot/" + ore] = new() { Volume = .13m, Mass = 1 }; }
    p.Items["Uranium"] = new() { Volume = .05m, Mass = 1 }; p.Items["Part"] = new() { Volume = 5, Mass = 20, Integral = true };
    for (int i = 0; i < inventories; i++) p.Inventories.Add(new() { Block = 10000 + i, MaxVolume = 100000, MaxMass = 100000000 });
    int[] all = Enumerable.Range(0, inventories).ToArray();
    // Iron is there in plenty, nickel lasts for a while, the rest is missing.
    for (int i = 0; i < inventories; i += 8) p.Inventories[i].Stacks.Add(new() { Item = "Ore/Iron", Amount = 5000 });
    for (int i = 1; i < inventories; i += 16) p.Inventories[i].Stacks.Add(new() { Item = "Ore/Nickel", Amount = 300 });
    p.Inventories[2].Stacks.Add(new() { Item = "Uranium", Amount = 5000 });
    int Sink(long block, double required) { p.Sinks.Add(new() { Block = block, Resource = OfflineModel.Electricity, Group = "g", Priority = 5, Required = required, Powered = true }); return p.Sinks.Count - 1; }
    for (int i = 0; i < 100; i++) Sink(20000 + i, .01);
    OfflineMaterial Material(string item, decimal amount) => new() { Item = item, Amount = amount, Inventories = all };
    for (int i = 0; i < refineries; i++)
        p.Production.Add(new() { Block = 30000 + i, Refinery = true, Enabled = true, TickFrames = 10, IdlePower = .001, OperationalPower = .5, PowerSink = Sink(30000 + i, .001),
            Recipes = (blocked ? ores.Reverse() : ores.Take(1)).Select((ore, k) => new OfflineRecipe { Id = ore, UnitsPerFrame = .02 + .001 * k, Inputs = [Material("Ore/" + ore, 1)], Outputs = [Material("Ingot/" + ore, .7m)] }).ToList() });
    for (int i = 0; i < assemblers; i++)
        p.Production.Add(new() { Block = 40000 + i, Enabled = true, TickFrames = 10, IdlePower = .001, OperationalPower = .3, PowerSink = Sink(40000 + i, .001),
            Recipes = [new() { Id = "Part", UnitsPerFrame = .01, Inputs = [Material("Ingot/Iron", 20), Material("Ingot/Gold", 1)], Outputs = [Material("Part", 1)] },
                new() { Id = "Plate", UnitsPerFrame = .0007, Inputs = [Material("Ingot/Iron", 21)], Outputs = [Material("Part", 1)] }],
            Queue = [new() { Recipe = "Part", Amount = 1000 }, new() { Recipe = "Plate", Amount = 100000 }] });
    for (int i = 0; i < batteries; i++)
    {
        p.Storage.Add(new() { Block = 50000 + i, Kind = "Battery", Resource = OfflineModel.Electricity, Group = "b", Pair = true, Amount = 1, Capacity = 3, MaxInput = 12, InputConversion = 1.0 / 216000, RechargeEfficiency = .8, TickFrames = 100, ElapsedFrames = i % 100 });
        p.Sources.Add(new() { Block = 50000 + i, Resource = OfflineModel.Electricity, Group = "b", Kind = "Battery", Priority = 2, Maximum = 12, Storage = i, StorageCost = 1.0 / 216000 });
    }
    for (int i = 0; i < reactors; i++)
        p.Sources.Add(new() { Block = 60000 + i, Resource = OfflineModel.Electricity, Group = "r", Kind = "Reactor", Priority = 1, Maximum = .1, FuelTickFrames = 6000, FuelElapsedFrames = i * 7, Fuel = [new() { Item = "Uranium", Amount = 1m / 216000, Inventories = [2] }] });
    return p;
}

// bench HOURS SECONDS [full] [sun]: full batteries, solar panels that carry most of the load at noon.
if (args is ["bench", var hours, var seconds, ..])
{
    var p = Base(30, 39, 636, 200, 258, true);
    if (args.Contains("full")) foreach (var s in p.Storage) { s.Amount = s.Capacity; s.Full = true; }
    if (args.Contains("sun"))
        p.Sources.Add(new() { Block = 80000, Resource = OfflineModel.Electricity, Group = "s", Kind = "Environmental", Priority = 0, Maximum = 20, Curve = Enumerable.Range(0, 72).Select(i => Math.Max(0, Math.Sin(i * Math.PI / 36))).ToArray() });
    long started = Stopwatch.GetTimestamp();
    var r = OfflineModel.Simulate(p, (long)(double.Parse(hours) * Hour), long.MaxValue / 4, int.MaxValue, double.Parse(seconds), double.Parse(seconds) / 5);
    double took = Stopwatch.GetElapsedTime(started).TotalSeconds;
    Console.WriteLine($"{r.Events} steps, {took:F2} s, {took * 1000 / r.Events:F2} ms a step, {r.Frames / (double)Hour:F3} h of {hours} h, produced {r.ProductionUnits.Values.Sum():F0}");
    return;
}

// Random small bases: queues, shortages, full cargos, gas and fuel limits.
OfflineProfile Small(int seed)
{
    var random = new Random(seed);
    var p = Base(random.Next(1, 5), random.Next(1, 5), random.Next(4, 12), random.Next(0, 3), random.Next(1, 4), random.Next(2) == 0);
    foreach (var inventory in p.Inventories)
    {
        inventory.Stacks.Clear();
        inventory.MaxVolume = random.Next(3) == 0 ? random.Next(5, 200) : 20000;
        foreach (string item in p.Items.Keys) if (random.Next(5) == 0) inventory.Stacks.Add(new() { Item = item, Amount = random.Next(1, 400) / (p.Items[item].Volume > 1 ? 40 + 0m : 1m) });
    }
    p.Inventories[2].Stacks.Add(new() { Item = "Uranium", Amount = random.Next(1, 200) / 100m });
    foreach (var production in p.Production)
    {
        // Each block reaches its own part of the network and takes some of the recipes.
        int[] reach = Enumerable.Range(0, p.Inventories.Count).Where(_ => random.Next(3) > 0).Append(0).Distinct().Order().ToArray();
        foreach (var recipe in production.Recipes) foreach (var material in recipe.Inputs.Concat(recipe.Outputs)) material.Inventories = reach;
        production.TickFrames = (uint)random.Next(1, 7) * 10;
    }
    return p;
}

Dictionary<string, decimal> Totals(OfflineProfile p) => p.Inventories.SelectMany(i => i.Stacks).GroupBy(s => s.Item).ToDictionary(g => g.Key, g => g.Sum(s => s.Amount));
bool Same(Dictionary<string, decimal> a, Dictionary<string, decimal> b) => a.Keys.Union(b.Keys).All(k => Math.Abs(a.GetValueOrDefault(k) - b.GetValueOrDefault(k)) < .00001m);

// Leaving out the rechecks of recipes that nothing can make feasible changes no total.
long steps = 0, polled = 0; int ties = 0;
for (int seed = 0; seed < 400; seed++)
{
    OfflineProfile p = Small(seed), q = Copy(p);
    var r = OfflineModel.Simulate(p, Hour / 4, long.MaxValue / 4);
    var old = PollingModel.Simulate(q, Hour / 4, long.MaxValue / 4);
    // Exactly one item's worth of ingots left, up to a rounding error of 1e-14: whether that item is made is luck.
    if (p.Production.Where(x => !x.Refinery).SelectMany(x => x.Recipes).SelectMany(x => x.Inputs).Any(m => Math.Abs(Totals(p).GetValueOrDefault(m.Item) - m.Amount) is > 0 and < .000000001m)) { ties++; continue; }
    Check(Same(Totals(p), Totals(q)), $"base {seed}: totals {JsonSerializer.Serialize(Totals(p))} instead of {JsonSerializer.Serialize(Totals(q))}");
    Check(p.Production.Zip(q.Production).All(x => x.First.Queue.Sum(i => i.Amount) == x.Second.Queue.Sum(i => i.Amount)), $"base {seed}: queues");
    steps += r.Events; polled += old.Events;
}
Console.WriteLine($"400 small bases: {steps} steps, {polled} with the rechecks, {ties} undecided");
Check(ties < 5, "few ties");
Check(steps * 3 < polled, "the rechecks are gone");

// A large base's wake ends at the time limit, with the part it got to and nothing more.
var full = Base(30, 39, 636, 200, 258, true); var limited = Copy(full); var part = Copy(full);
long at = Stopwatch.GetTimestamp();
var cut = OfflineModel.Simulate(limited, 10 * Hour, long.MaxValue / 4, int.MaxValue, .5);
double spent = Stopwatch.GetElapsedTime(at).TotalSeconds;
Console.WriteLine($"large base, 10 h, limit 0.5 s: {spent:F2} s, {cut.Events} steps, {cut.Frames / (double)Hour:F2} h credited");
Check(spent < 5, $"the limit holds ({spent:F1} s)");
Check(cut.Capped && cut.OutOfTime && cut.Frames > 0 && cut.Frames < 10 * Hour, "cut off");
Check(limited.SimulatedThrough == 10 * Hour, "the rest is forfeited, not kept for another wake");
var after = OfflineModel.Simulate(part, cut.Frames, long.MaxValue / 4); var next = OfflineModel.Simulate(full, cut.Frames + 1, long.MaxValue / 4);
Check(cut.ProductionUnits.All(x => x.Value >= after.ProductionUnits.GetValueOrDefault(x.Key) - 1e-6 && x.Value <= next.ProductionUnits.GetValueOrDefault(x.Key) + 1e-6), "the credit is that of the frames it got to");
Check(!after.Capped && !after.OutOfTime, "without a limit it runs to the end");
Console.WriteLine($"PASS {checks} large base checks (made-up bases, no native host)");
