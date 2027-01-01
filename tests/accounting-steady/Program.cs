using System.Diagnostics;
using System.Text.Json;
using Concealment.Accounting;

// SE-3421: made-up bases that keep producing: refineries, assemblers, full and charging batteries, reactors, ice,
// hydrogen engines, sun, a safe zone. StepModel calculates every step, OfflineModel jumps over the steady stretches.
const long Hour = 216000;
const string Power = OfflineModel.Electricity, Gas = "Hydrogen", Fuel = "Uranium", Ice = "Ice", Chips = "Chips";
T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, OfflineProfile.Json), OfflineProfile.Json)!;
int checks = 0;
var failed = new List<string>();
void Check(bool value, string why) { if (!value) failed.Add(why); checks++; }

OfflineProfile Base(int seed, int scale = 1)
{
    var random = new Random(seed);
    int Up(int least, int most) => random.Next(least, most + 1) * scale;
    bool Maybe(int of) => random.Next(of) == 0;
    var p = new OfflineProfile { Group = seed + 1, SunPeriodFrames = 7200 * 60 };
    string[] ores = ["Iron", "Nickel", "Cobalt", "Silver", "Gold", "Stone"];
    foreach (string ore in ores) { p.Items["Ore/" + ore] = new() { Volume = .37m, Mass = 1 }; p.Items["Ingot/" + ore] = new() { Volume = .13m, Mass = 1 }; }
    p.Items[Fuel] = new() { Volume = .05m, Mass = 1 }; p.Items[Ice] = new() { Volume = .37m, Mass = 1 }; p.Items[Chips] = new() { Volume = 1, Mass = 1, Integral = true };
    p.Items["Plate"] = new() { Volume = 3, Mass = 20, Integral = true }; p.Items["Part"] = new() { Volume = 8, Mass = 25, Integral = true };
    int cargos = Up(3, 8);
    for (int i = 0; i < cargos; i++)
    {
        p.Inventories.Add(new() { Block = 10000 + i, MaxVolume = Maybe(4) ? random.Next(1000, 20000) : 400000, MaxMass = 100000000 });
        foreach (string ore in ores) if (Maybe(3)) p.Inventories[i].Stacks.Add(new() { Item = "Ore/" + ore, Amount = random.Next(50, Maybe(2) ? 1500 : 60000) });
        if (Maybe(3)) p.Inventories[i].Stacks.Add(new() { Item = Ice, Amount = random.Next(100, 20000) });
    }
    int[] all = Enumerable.Range(0, cargos).ToArray();
    int Sink(long block, double required) { p.Sinks.Add(new() { Block = block, Resource = Power, Group = "g", Priority = 5, Required = required, Powered = true }); return p.Sinks.Count - 1; }
    OfflineMaterial Of(string item, decimal amount) => new() { Item = item, Amount = amount, Inventories = all };
    for (int i = 0; i < Up(1, 4); i++) Sink(20000 + i, .01 * random.Next(1, 60));
    int refineries = Up(1, 4), assemblers = Up(0, 3), batteries = Up(0, 4), reactors = Up(1, 4), engines = random.Next(0, 3);
    for (int i = 0; i < refineries; i++)
        p.Production.Add(new() { Block = 30000 + i, Refinery = true, Enabled = true, TickFrames = 10, IdlePower = .001, OperationalPower = .56, PowerSink = Sink(30000 + i, .001),
            Recipes = ores.OrderBy(_ => random.Next()).Select(ore => new OfflineRecipe { Id = ore, UnitsPerFrame = .001 * random.Next(2, 90), Inputs = [Of("Ore/" + ore, 1)],
                Outputs = ore == "Stone" ? [Of("Ingot/Iron", .03m), Of("Ingot/Nickel", .0024m), Of("Ingot/Stone", .014m)] : [Of("Ingot/" + ore, .01m * random.Next(5, 71))] }).ToList() });
    for (int i = 0; i < assemblers; i++)
        p.Production.Add(new() { Block = 40000 + i, Enabled = true, Repeat = Maybe(5), TickFrames = 10, IdlePower = .001, OperationalPower = .3, PowerSink = Sink(40000 + i, .001),
            Recipes = [new() { Id = "Plate", UnitsPerFrame = .0001 * random.Next(5, 200), Inputs = [Of("Ingot/Iron", 7)], Outputs = [Of("Plate", 1)] },
                new() { Id = "Part", UnitsPerFrame = .0001 * random.Next(5, 90), Inputs = [Of("Ingot/Nickel", 2), Of("Ingot/Cobalt", 1), Of("Plate", 1)], Outputs = [Of("Part", 1)] }],
            Queue = [new() { Recipe = "Plate", Amount = random.Next(10, 20000) }, new() { Recipe = "Part", Amount = random.Next(10, 3000) }] });
    for (int i = 0; i < batteries; i++)
    {
        p.Storage.Add(new() { Block = 50000 + i, Kind = "Battery", Resource = Power, Group = "b", Pair = true, Amount = Maybe(3) ? random.NextDouble() * 3 : 3, Capacity = 3, MaxInput = 12,
            InputConversion = 1.0 / 216000, RechargeEfficiency = .8, TickFrames = 100, ElapsedFrames = random.Next(8) * 12 });
        p.Storage[^1].Full = p.Storage[^1].Amount == 3;
        p.Sources.Add(new() { Block = 50000 + i, Resource = Power, Group = "b", Kind = "Battery", Priority = 2, Maximum = 12, Storage = i, StorageCost = 1.0 / 216000 });
    }
    int tick = Maybe(3) ? 6000 : 3600;
    for (int i = 0; i < reactors; i++)
    {
        p.Inventories.Add(new() { Block = 60000 + i, MaxVolume = 8000, MaxMass = 100000000, Stacks = [new() { Item = Fuel, Amount = Maybe(3) ? random.Next(1, 300) / 100m : random.Next(20, 400) }] });
        p.Sources.Add(new() { Block = 60000 + i, Resource = Power, Group = "r", Kind = "Reactor", Priority = Maybe(4) ? 2 : 3, Maximum = Maybe(2) ? 15 : .5, FuelTickFrames = tick, FuelElapsedFrames = random.Next(tick / 100) * 100,
            Fuel = [new() { Item = Fuel, Amount = 1m / 216000, Inventories = [p.Inventories.Count - 1] }] });
    }
    if (engines > 0)
    {
        int tank = p.Storage.Count;
        p.Storage.Add(new() { Block = 70000, Kind = "Tank", Resource = Gas, Group = "h", Priority = 4, Amount = random.Next(0, 500000), Capacity = 500000, MaxInput = 25000, InputConversion = 1.0 / 60 });
        p.Sources.Add(new() { Block = 70000, Resource = Gas, Group = "h", Kind = "Tank", Priority = 4, Maximum = 25000, Storage = tank, StorageCost = 1.0 / 60 });
        p.Sources.Add(new() { Block = 70001, Resource = Gas, Group = "h", Kind = "Generator", Priority = 3, Maximum = 500, PowerSink = Sink(70001, .001), IdlePower = .001, OperationalPower = .5, PowerFeedback = Maybe(2), Producing = true,
            Fuel = [Of(Ice, .1m / 60)] });
        for (int i = 0; i < engines; i++)
        {
            p.Storage.Add(new() { Block = 71000 + i, Kind = "Engine", Resource = Gas, Group = "e", Priority = 1, Amount = 16000, Capacity = 16000, MaxInput = 2000, InputConversion = 1.0 / 60 });
            p.Sources.Add(new() { Block = 71000 + i, Resource = Power, Group = "r", Kind = "Engine", Priority = Maybe(2) ? 2 : 3, Maximum = 5, Storage = p.Storage.Count - 1, StorageCost = 100.0 / 60 });
        }
    }
    if (Maybe(4))
        p.Sources.Add(new() { Block = 80000, Resource = Power, Group = "s", Kind = "Environmental", Priority = 1, Maximum = .3 * scale, Curve = Enumerable.Range(0, 24).Select(i => Math.Max(0, Math.Sin(i * Math.PI / 12))).ToArray() });
    if (Maybe(4))
    {
        p.Inventories[0].Stacks.Add(new() { Item = Chips, Amount = random.Next(1, 40) });
        p.Upkeep.Add(new() { Block = 90000, RemainingFrames = random.Next(1, 216000), PeriodFrames = 216000, Enabled = true, PowerSink = Sink(90000, .5), OperationalPower = .5, IdlePower = .001, ActivationFrames = 600, Chips = new() { Item = Chips, Amount = 1, Inventories = [0] } });
    }
    return p;
}

Dictionary<string, double> Totals(OfflineProfile p) => p.Inventories.SelectMany(i => i.Stacks).GroupBy(s => s.Item).ToDictionary(g => g.Key, g => (double)g.Sum(s => s.Amount));
var burns = new List<double>(); int flickering = 0;
(double Steps, double Plain) Compare(string name, OfflineProfile p, double hours, bool estimate = false)
{
    var plain = Copy(p); var before = Totals(p); long frames = (long)(hours * Hour);
    long at = Stopwatch.GetTimestamp(); var r = OfflineModel.Simulate(p, frames, frames, 1000000, double.PositiveInfinity, estimate ? 0 : double.PositiveInfinity); double took = Stopwatch.GetElapsedTime(at).TotalSeconds;
    at = Stopwatch.GetTimestamp(); var s = StepModel.Simulate(plain, frames, frames, 400000); double slow = Stopwatch.GetElapsedTime(at).TotalSeconds;
    // Short of power, an empty battery switches on and off each frame: nothing is steady, and the wake's limits apply.
    if (s.Capped) { flickering++; return (0, 0); }
    var a = Totals(p); var b = Totals(plain);
    double charge = p.Storage.Where(x => x.Kind == "Battery").Sum(x => x.Amount), expected = plain.Storage.Where(x => x.Kind == "Battery").Sum(x => x.Amount);
    // When the power runs out, its last bit decides which machine stops first.
    double loose = p.Storage.Any(x => x.Kind == "Battery") && expected < .01 * p.Storage.Count(x => x.Kind == "Battery") ? .1 : .002;
    foreach (string item in a.Keys.Union(b.Keys))
    {
        double jumped = a.GetValueOrDefault(item), full = b.GetValueOrDefault(item), moved = Math.Abs(full - before.GetValueOrDefault(item));
        // An assembler's last item may finish on the other side of the end.
        // Nor may the ingots for it be used yet.
        double close = (p.Items[item].Integral ? 1.01 : item.StartsWith("Ingot/") ? 7 : 0) * p.Production.Count(x => !x.Refinery) + 1e-3 + 1e-6 * full;
        if (item is Fuel or Ice)
        {
            if (moved > .1) burns.Add((full - jumped) / moved);
            Check(jumped <= full + (estimate ? .03 : .005) * moved + close, $"{name}: {item} left {jumped} instead of {full}, {(jumped - full) / moved:P2} of the use");
            // The estimate errs towards using more; ice for engines that only cover peaks most of all.
            Check(jumped >= full - (estimate ? .5 : .005) * moved - close, $"{name}: {item} left only {jumped} instead of {full}, {(jumped - full) / moved:P2} of the use");
        }
        else
            Check(Math.Abs(jumped - full) <= loose * moved + close, $"{name}: {item} {jumped} instead of {full}, {(jumped - full) / moved:P2} of the change");
    }
    Check(charge <= expected + .01 * p.Storage.Count, $"{name}: batteries {charge} instead of {expected}");
    // Reactors, solar panels and batteries together deliver the same energy.
    double energy = r.ProducerEnergyMWh.Values.Sum(), all = s.ProducerEnergyMWh.Values.Sum();
    Check(Math.Abs(energy - all) <= Math.Max(loose, .02) * all + .01, $"{name}: {energy} MWh delivered instead of {all}");
    Check(!r.Capped && r.Frames == s.Frames, name + ": calculated to the end");
    if (estimate) Console.WriteLine($"{name}, {hours} h: {r.Events} steps, {took:F2} s; {s.Events} steps, {slow:F2} s without jumps");
    return (r.Events, s.Events);
}

// Full batteries under solar panels that carry the whole load at noon: the reactors work only when the sun is low.
OfflineProfile Sunny(double sun, double load, double reactor, bool large, double ticked = 0, double amount = 50, double capacity = 100, double solar = 3, double zone = 0, double zoneFrames = 0)
{
    var p = new OfflineProfile { Group = 1, SunPeriodFrames = 7200 * 60, SunFrame = sun * 7200 * 60 };
    p.Items[Fuel] = new() { Volume = .05m, Mass = 1 }; p.Items["Ore/Iron"] = new() { Volume = .37m, Mass = 1 }; p.Items["Ingot/Iron"] = new() { Volume = .13m, Mass = 1 };
    p.Items["Plate"] = new() { Volume = .01m, Mass = 1, Integral = true };
    p.Inventories.Add(new() { Block = 1, MaxVolume = 4000000, MaxMass = 1000000000, Stacks = [new() { Item = "Ore/Iron", Amount = 3000000 }] });
    OfflineMaterial Of(string item, decimal amount) => new() { Item = item, Amount = amount, Inventories = [0] };
    foreach (double required in new[] { load, .001, .001 }) p.Sinks.Add(new() { Block = 2 + p.Sinks.Count, Resource = Power, Group = "g", Priority = 5, Required = required, Powered = true });
    p.Production.Add(new() { Block = 3, Refinery = true, Enabled = true, TickFrames = 10, IdlePower = .001, OperationalPower = .56, PowerSink = 1,
        Recipes = [new() { Id = "Iron", UnitsPerFrame = .02, Inputs = [Of("Ore/Iron", 1)], Outputs = [Of("Ingot/Iron", .7m)] }] });
    p.Production.Add(new() { Block = 4, Enabled = true, Repeat = true, TickFrames = 10, IdlePower = .001, OperationalPower = .1, PowerSink = 2,
        Recipes = [new() { Id = "Plate", UnitsPerFrame = .05, Inputs = [Of("Ore/Iron", .1m)], Outputs = [Of("Plate", 1)] }], Queue = [new() { Recipe = "Plate", Amount = 1 }] });
    for (int i = 0; i < 2; i++)
    {
        bool half = large && i == 0;
        p.Storage.Add(new() { Block = 50 + i, Kind = "Battery", Resource = Power, Group = "b", Pair = true, Amount = half ? amount : 3, Capacity = half ? capacity : 3, MaxInput = 12,
            InputConversion = 1.0 / 216000, RechargeEfficiency = .8, TickFrames = 100, ElapsedFrames = ticked, Full = !half });
        p.Sources.Add(new() { Block = 50 + i, Resource = Power, Group = "b", Kind = "Battery", Priority = 2, Maximum = 12, Storage = i, StorageCost = 1.0 / 216000 });
        p.Inventories.Add(new() { Block = 60 + i, MaxVolume = 8000, MaxMass = 100000000, Stacks = [new() { Item = Fuel, Amount = 5000 }] });
        p.Sources.Add(new() { Block = 60 + i, Resource = Power, Group = "r", Kind = "Reactor", Priority = 3, Maximum = reactor, FuelTickFrames = 3600, FuelElapsedFrames = i * 600,
            Fuel = [new() { Item = Fuel, Amount = 1m / 216000, Inventories = [i + 1] }] });
    }
    p.Sources.Add(new() { Block = 80, Resource = Power, Group = "s", Kind = "Environmental", Priority = 1, Maximum = solar, Curve = Enumerable.Range(0, 24).Select(i => Math.Max(0, Math.Sin(i * Math.PI / 12))).ToArray() });
    if (zone > 0)
    {
        p.Items[Chips] = new() { Volume = 1, Mass = 1, Integral = true }; p.Inventories[0].Stacks.Add(new() { Item = Chips, Amount = 1 });
        p.Sinks.Add(new() { Block = 90, Resource = Power, Group = "g", Priority = 5, Required = zone, Powered = true });
        p.Upkeep.Add(new() { Block = 90, RemainingFrames = zoneFrames, PeriodFrames = 216000, Enabled = true, PowerSink = 3, OperationalPower = zone, IdlePower = .001, ActivationFrames = 600, Chips = Of(Chips, 1) });
    }
    return p;
}

foreach (double sun in new[] { 0, .25, .5, .75 }) foreach (double hours in new[] { 1.0, 10 }) Compare($"sun from {sun}", Sunny(sun, 2, 15, false), hours, true);
foreach (double sun in new[] { .25, .5 }) Compare($"a large battery, sun from {sun}", Sunny(sun, 1, .15, true), 1, true);

// Fuel against the energy delivered: the full calculation charges a reactor its output of one instant, up to half off here.
void Energy(string name, OfflineProfile p, double hours, bool shortage = false)
{
    var plain = Copy(p); var start = Copy(p); double fuel = Totals(p)[Fuel]; long frames = (long)(hours * Hour);
    var r = OfflineModel.Simulate(p, frames, frames, 1000000, double.PositiveInfinity, 0); var s = StepModel.Simulate(plain, frames, frames, 1000000);
    double Reactors(OfflineResult x) => x.ProducerEnergyMWh.GetValueOrDefault(60) + x.ProducerEnergyMWh.GetValueOrDefault(61);
    double energy = Reactors(r), full = Reactors(s), used = fuel - Totals(p)[Fuel];
    Check(energy >= .97 * full - .05 && energy <= 1.04 * full + .05, $"{name}: reactors delivered {energy:F2} MWh instead of {full:F2}");
    // Until the first common settlement a reactor is charged the native way.
    Check(used >= (shortage ? .99 : 1.1) * energy - .1 && used <= 1.2 * energy + .1, $"{name}: {used:F2} uranium for {energy:F2} MWh");
    double charge = p.Storage.Sum(x => x.Amount), expected = plain.Storage.Sum(x => x.Amount);
    Check(charge <= expected + .05 && charge >= .95 * expected - .05, $"{name}: batteries {charge:F2} instead of {expected:F2}");
    var a = Totals(p); var b = Totals(plain);
    var before = Totals(start);
    foreach (string item in b.Keys.Where(k => k != Fuel)) Check(Math.Abs(a.GetValueOrDefault(item) - b[item]) <= 2 + (shortage ? .02 * Math.Abs(b[item] - before.GetValueOrDefault(item)) : 0), $"{name}: {item} {a.GetValueOrDefault(item)} instead of {b[item]}");
    if (!shortage) Check(!r.Capped && r.Events * 2 < s.Events, $"{name}: {r.Events} steps instead of {s.Events}");
}
// A battery fills up, a safe zone runs out of chips: the reactors deliver much less afterwards.
Energy("a battery of 8 MWh fills up", Sunny(0, 1, 15, true, 0, 5, 8, 0), 10);
Energy("a battery of 30 MWh fills up", Sunny(0, 1, 5, true, 0, 5, 30, 0), 10);
Energy("a battery of 30 MWh fills up, sun", Sunny(0, 1, 5, true, 0, 5, 30, 6), 10);
Energy("a safe zone runs out", Sunny(0, 1, 15, false, solar: 0, zone: 5, zoneFrames: 60000), 10);
var mix = new Random(11);
for (int i = 0; i < 60; i++)
{
    double load = mix.NextDouble() * 3 + .2, solar = mix.Next(3) == 0 ? 0 : mix.NextDouble() * 8, capacity = new[] { 3.0, 6, 20, 60 }[mix.Next(4)], amount = capacity * mix.NextDouble();
    double reactor = new[] { 2.0, 5, 15 }[mix.Next(3)], zone = mix.Next(4) == 0 ? mix.NextDouble() * 2 : 0; int zoneFrames = mix.Next(1000, 200000); double sun = mix.NextDouble();
    Energy($"mix {i}", Sunny(sun, load, reactor, true, 0, amount, capacity, solar, zone, zoneFrames), 5);
}
// Sun and weak reactors that can't always carry the load: the full batteries drain, at first hardly visibly.
Energy("weak reactors, 6 MWh", Sunny(.3, .94, .6, true, 0, 6, 6, 1.73), 20);
Energy("weak reactors, 6 MWh, more sun", Sunny(.3, .66, .6, true, 0, 5.6, 6, 4.71), 20);
Energy("weak reactors, 20 MWh", Sunny(.3, 2.11, 1, true, 0, 19.8, 20, 4.43), 20);
Energy("weak reactors, 60 MWh", Sunny(.3, 2.14, 1, true, 0, 52.4, 60, 7.73), 20);
for (int i = 0; i < 40; i++)
{
    double load = mix.NextDouble() * 2 + .2, solar = 1 + mix.NextDouble() * 7, capacity = new[] { 6.0, 20, 60 }[mix.Next(3)], amount = capacity * (.5 + mix.NextDouble() / 2);
    Energy($"weak mix {i}", Sunny(mix.NextDouble(), load, .4 + mix.NextDouble() * 1.2, true, 0, amount, capacity, solar), 5);
}
// Short of power for hours: what the reactors can't deliver must not appear, and the estimates end when a battery gets empty.
for (int i = 0; i < 40; i++)
{
    double load = 1.5 + mix.NextDouble() * 2, capacity = new[] { 3.0, 6, 20 }[mix.Next(3)];
    Energy($"short mix {i}", Sunny(mix.NextDouble(), load, .5 + mix.NextDouble() * .7, true, 0, capacity * mix.NextDouble(), capacity, mix.NextDouble() * 3, mix.NextDouble() * 2, 800000), 10, true);
}
// The ore runs out, then the batteries get full and nothing moves: StorageCycles skips ahead within a period that is being measured.
for (int i = 0; i < 12; i++)
{
    var idle = Sunny(.01, .9 + .01 * i, .6, true, 0, 2.7, 20, 6.4);
    idle.Inventories[0].Stacks[0].Amount = 7300;
    Energy($"out of ore {i}", idle, 20);
}
// The battery's timer is about to end when the estimates start.
foreach (long frames in new[] { 3, 50, 99, 150 })
{
    try { Check(!OfflineModel.Simulate(Sunny(.5, 2, 15, false, 96), frames, frames, 1000, double.PositiveInfinity, 0).Capped, $"{frames} frames: calculated to the end"); }
    catch (InvalidDataException e) { Check(false, $"{frames} frames: {e.Message}"); }
}
burns.Clear();

int bases = args.Length > 0 ? int.Parse(args[0]) : 40; double away = args.Length > 1 ? double.Parse(args[1]) : 10;
double steps = 0, all = 0;
for (int seed = 0; seed < bases; seed++) { var (x, y) = Compare($"base {seed}", Base(seed), away); steps += x; all += y; }
burns.Sort();
Console.WriteLine($"{bases} random bases, {away} h: {steps} steps instead of {all}; fuel used {burns[0]:P2} to {burns[^1]:P2} more, median {burns[burns.Count / 2]:P2}; {flickering} short of power left out");
burns.Clear();
// Large bases, where the exact calculation takes too long: estimated from the start here, after a fifth of the limit in a wake.
foreach (int seed in args.Length > 2 ? args[2].Split(',').Select(int.Parse) : [1003, 1006, 1014, 1015]) Compare($"large base {seed}", Base(seed, 10), away / 2, true);
burns.Sort();
if (burns.Count > 0) Console.WriteLine($"large bases: fuel used {burns[0]:P2} to {burns[^1]:P2} more");
foreach (string why in failed.Take(40)) Console.WriteLine("FAIL " + why);
Console.WriteLine($"{(failed.Count == 0 ? "PASS" : "FAIL")} {checks - failed.Count} of {checks} steady operation checks (made-up bases, no native host)");
return failed.Count == 0 ? 0 : 1;
