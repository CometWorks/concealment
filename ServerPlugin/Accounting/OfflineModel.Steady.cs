// Copyright (c) 2026 CometWorks. Extracted from Cluster (MIT origin).
// See ServerPlugin/Accounting/LICENSE and NOTICE for the retained permission notice.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Concealment.Accounting;

internal static partial class OfflineModel
{
	/// <summary>Skips the periods of a base in steady operation, where <see cref="StorageCycles"/> can't: its stocks move.
	/// A period is the common multiple of the battery and reactor timers. After one in which nothing but the stocks
	/// changed, the base jumps ahead by many, and the period after the jump is calculated as usual. If that one is the
	/// same as the one before the jump, so are those between: what decides a step (is there enough of an item, does it
	/// fit) is linear in the stocks, so what holds at both ends holds in between. If not, the jump is taken back and a
	/// shorter one tried. Assemblers finish whole items and safe zones use chips at their own pace: those are counted, not repeated.</summary>
	private sealed class SteadyJump(OfflineProfile p, OfflineResult result, double duration)
	{
		private const double LongestPeriod = 36000, Close = 1e-6;
		private Snapshot start, before; // the running period's first state; the state a jump not yet confirmed left
		private Change change; // of the period before that jump
		private readonly List<Change> means = []; // one per state of the base: the sun's output returns each day
		private const int MostMeans = 200;
		private double[] recent; // the State of the last period
		private double settledFrom, charge; // from when on it may count, and the charge of its nearly full batteries
		private bool counts;
		private readonly double[] charged = p.Sources.Select(_ => double.NaN).ToArray(); // per reactor, the energy its fuel is paid for
		private double period, periods, badFrom = double.PositiveInfinity, notBefore;
		private OfflineRecipe[] choices;
		private double[] rates, suns; // suns: the solar output
		private bool changed;
		private readonly Dictionary<(int, string), decimal> assembled = new(), settled = new();

		internal bool Estimates; // jump also where fuel can only be estimated
		internal bool Unconfirmed => before != null;
		internal Dictionary<(int, string), decimal> Assembled => assembled;
		internal Dictionary<(int, string), decimal> Settled => settled;

		/// <summary>Output times frames to charge a reactor for when its timer ends; <paramref name="sampled"/> is the native value.</summary>
		internal double Settlement(int source, double sampled)
		{
			if (!Estimates) return sampled;
			double energy = CollectionExtensions.GetValueOrDefault(result.ProducerEnergyMWh, p.Sources[source].Block), paid = charged[source];
			charged[source] = energy;
			return double.IsNaN(paid) ? sampled : 216000 * (energy - paid) * (1 + ReactorMargin);
		}

		private Snapshot Take(double elapsed) => new(p, result, elapsed, charged, Estimates);

		/// <summary>The frames until the running period ends: a step ends there.</summary>
		internal double Left(double elapsed) => start == null ? double.PositiveInfinity : Math.Max(Close, start.Elapsed + period - elapsed);

		/// <summary>After each step. <paramref name="sunEnd"/> is where the sun changes the solar output next.</summary>
		internal void Step(ref double elapsed, double step, OfflineRecipe[] choice, double[] rate, double[] maximum, double sunEnd)
		{
			double[] sun = maximum.Where((_, i) => p.Sources[i].Curve is { Length: > 1 }).ToArray();
			if (choices == null) { choices = choice; rates = rate; suns = sun; }
			else if (!choices.AsSpan().SequenceEqual(choice) || !Near(rates, rate) || !Near(suns, sun)) changed = true;
			if (start != null && elapsed - start.Elapsed > period + Close) changed = true; // StorageCycles skipped ahead within the period: it is no measure
			if (changed && Unconfirmed) { Shorten(ref elapsed); return; }
			if (start != null && elapsed - start.Elapsed < period - Close) return;
			if (start == null && (!Estimates && Swings(p, false) || Short(p))) return;
			if (start == null && step * 2 > Period()) { Drop(ref elapsed); return; } // too few steps to save any
			var now = Take(elapsed);
			var latest = start == null || changed ? null : Change.Between(start, now, assembled, settled, p);
			if (Unconfirmed)
			{
				if (latest == null || !latest.Same(change)) { Shorten(ref elapsed); return; }
				before = null;
			}
			if (elapsed > badFrom) badFrom = double.PositiveInfinity;
			var (kept, speed, light) = (choices, rates, suns);
			double length = period;
			Begin(now);
			if (latest == null || length != period) return; // the next period may be shorter, like when a battery gets full
			if (latest.Swings)
			{
				if (!latest.Even) return;
				double[] state = State(speed, light);
				// Only batteries that are nearly full make the output uneven.
				bool even = p.Storage.All(s => Band(s) <= 0 || Charges(s));
				if (recent == null || !Near(recent, state)) { recent = state; settledFrom = elapsed + (even ? 0 : SettlingFrames); counts = false; }
				double held = p.Storage.Where(s => s.Kind == "Battery" && !Charges(s)).Sum(s => s.Amount);
				counts |= elapsed >= settledFrom && held <= charge + Close;
				charge = held;
				var mean = means.Find(m => m.SamePower(latest, state));
				if (mean == null || mean.Periods * period < (even ? EvenFrames : MeanFrames))
				{
					if (!counts) return;
					if (mean != null) mean.Include(latest);
					else
					{
						if (means.Count == MostMeans) means.RemoveAt(0);
						means.Add(mean = latest.Total(state));
					}
					if (mean.Periods * period < (even ? EvenFrames : MeanFrames)) return;
				}
				latest = latest.WithMean(mean, p);
			}
			if (elapsed < notBefore) return;
			double count = Math.Min(latest.Longest(p, now, kept, speed, period, duration), Math.Floor((sunEnd - elapsed) / period) - 1);
			if (badFrom < double.PositiveInfinity) count = Math.Min(count, Math.Floor((badFrom - elapsed) / period / 2));
			(before, change, choices, rates, suns) = (now, latest, kept, speed, light);
			Try(ref elapsed, Math.Floor(count));
		}

		/// <summary>The calculation ends: back to before a jump that isn't confirmed.</summary>
		internal void Drop(ref double elapsed)
		{
			if (Unconfirmed) { Shorten(ref elapsed, false); return; }
			start = null; choices = null; changed = false; assembled.Clear(); settled.Clear();
		}

		private void Begin(Snapshot now)
		{
			period = Period(); start = period > 0 && (Estimates || !now.Swings) && !Short(p) ? now : null;
			choices = null; changed = false; assembled.Clear(); settled.Clear();
		}

		private void Shorten(ref double elapsed, bool again = true)
		{
			badFrom = Math.Min(badFrom, before.Elapsed + (periods + 1) * period);
			before.Restore(p, result, charged); elapsed = before.Elapsed;
			Try(ref elapsed, again ? Math.Floor(periods / 2) : 0);
		}

		private void Try(ref double elapsed, double count)
		{
			var (kept, speed, light) = (change.Choices ?? choices, change.Rates ?? rates, change.Suns ?? suns);
			(change.Choices, change.Rates, change.Suns) = (kept, speed, light);
			for (; count >= 2; count = Math.Floor(count / 2))
			{
				if (change.Apply(p, result, kept, speed, period, count))
				{
					for (int i = 0; i < charged.Length; i++) charged[i] += change.Paid(p.Sources[i], count);
					periods = count; elapsed = before.Elapsed + count * period;
					start = Take(elapsed); choices = kept; rates = speed; suns = light; changed = false; assembled.Clear(); settled.Clear();
					return;
				}
				before.Restore(p, result, charged);
			}
			// Something changes within the next periods: calculate them.
			if (badFrom < double.PositiveInfinity) notBefore = badFrom + period;
			var at = before; before = null;
			Begin(at);
		}

		private static bool Ticks(OfflineStorage s) => s.Enabled && !s.Creative && s.TickFrames > 0;
		// In the band where native charging rounds and switches (see Sampling), a full battery swings by some 1e-4 of its
		// charge over minutes. It counts as standing still. Its recharging makes the output of reactors and engines, and with
		// it fuel and gas, uneven: those count at their mean over MeanFrames of calculated time with the same power use, plus
		// Margin. A reactor is charged its output of one instant for its whole timer. On average over many bases that is what
		// it delivers, in a single one it can be a sixth more. While fuel is estimated it is charged the energy it delivers,
		// plus ReactorMargin, also between the jumps: its timer stands still over a jump.
		private static bool Rests(OfflineStorage s, double amount) => Band(s) > 0 && s.Capacity - amount < Band(s);
		private static double Band(OfflineStorage s) => s.Kind == "Battery" && s.Mode != 2 ? s.MaxInput / 2160 : 0;
		internal const double SettleFrames = 3600; // while estimating, the reactors settle together
		private const double SettlingFrames = 1200; // charging tapers off after a change, the longer the weaker the reactors: that would spoil the new mean
		private const double EvenFrames = 600, MeanFrames = 3600, Margin = 0.03, ReactorMargin = 0.15;
		private static bool Charges(OfflineStorage s) => s.Kind == "Battery" && s.Capacity - s.Amount > 4 * Band(s);
		/// <summary>What the output of reactors and engines depends on: each state has its own mean. A battery counts as charging
		/// only well below its full charge: a full one that dips and recharges is one state, and the mean needs both halves.</summary>
		private double[] State(double[] speed, double[] light) => [.. speed, .. light,
			.. p.Storage.Select(s => Charges(s) ? 1.0 : 0),
			.. p.Upkeep.Select(z => z.Enabled && z.Exists && z.ActivationRemainingFrames <= Epsilon ? 1.0 : 0),
			.. p.Production.Select(x => x.Enabled && x.Queue.Count > 0 ? 1.0 : 0)];
		/// <summary>Whether the output is uneven, so that fuel, gas and energy count at their mean. While estimating that also goes
		/// for batteries which only charge or drain.</summary>
		private static bool Swings(OfflineProfile p, bool estimates) => p.Storage.Any(s => Rests(s, s.Amount))
			|| estimates && p.Storage.Any(s => Band(s) > 0);
		/// <summary>A battery is nearly empty. Short of power it switches the machines on and off each frame, and a step
		/// that ends with a period would give them a moment more. Nothing is steady then, so nothing is measured.</summary>
		private static bool Short(OfflineProfile p) => p.Storage.Any(s => s.Enabled && Band(s) > 0 && s.Amount <= 4 * Band(s));
		private static bool Settles(OfflineSource s) => s.FuelTickFrames > 0 && s.Fuel.Count > 0;

		private double Period()
		{
			double all = 1; bool any = false;
			var timers = p.Storage.Where(Ticks).Select(s => s.TickFrames);
			if (!Swings(p, Estimates)) timers = timers.Concat(p.Sources.Where(Settles).Select(s => Estimates ? SettleFrames : s.FuelTickFrames));
			foreach (double ticks in timers.Distinct())
			{
				any = true;
				if (ticks != Math.Truncate(ticks)) return 0;
				double a = all, b = ticks;
				while (b > 0) (a, b) = (b, a % b);
				all = all / a * ticks;
				if (all > LongestPeriod) return 0;
			}
			return any ? all : 0;
		}

		private static bool Near(double a, double b, double close = Close) => Math.Abs(a - b) <= close * Math.Max(1, Math.Abs(a));
		private static bool Near(double[] a, double[] b)
		{
			if (a.Length != b.Length) return false;
			for (int i = 0; i < a.Length; i++) if (!Near(a[i], b[i], 1e-9)) return false;
			return true;
		}

		/// <summary>What one period adds, without the assemblers' items.</summary>
		private sealed class Change
		{
			private Dictionary<(int Inventory, string Item), decimal> stocks, all;
			private double[] stores;
			private Dictionary<long, double>[] sums;
			private Dictionary<(long, string), decimal> fuel;
			private HashSet<string> fuels;
			private double[] power; // the State a mean belongs to
			private int[] ends;
			internal bool Even; // no tank, engine or fuel stack got full or empty in it
			internal bool Swings;
			private (OfflineSource Source, double Energy)[] burnt; // reactors, in units of their fuel's rate
			internal OfflineRecipe[] Choices;
			internal double[] Rates, Suns;
			internal int Periods = 1; // summed up in this

			internal static Change Between(Snapshot a, Snapshot b, Dictionary<(int, string), decimal> assembled, Dictionary<(int, string), decimal> settled, OfflineProfile p)
			{
				if (!a.Flags.AsSpan().SequenceEqual(b.Flags) || !Near(a.Phases, b.Phases)) return null;
				var all = new Dictionary<(int, string), decimal>();
				foreach (var stock in b.Stocks)
				{
					decimal delta = stock.Value - CollectionExtensions.GetValueOrDefault(a.Stocks, stock.Key);
					if (delta != 0) all[stock.Key] = delta;
				}
				var stocks = new Dictionary<(int, string), decimal>(all);
				bool swings = b.Swings;
				foreach (var item in swings ? assembled.Concat(settled) : assembled)
				{
					decimal rest = CollectionExtensions.GetValueOrDefault(stocks, item.Key) - item.Value;
					if (Math.Abs(rest) > 1e-15m) stocks[item.Key] = rest; else stocks.Remove(item.Key);
				}
				var fuels = Snapshot.FuelsOf(p);
				var burnt = swings ? p.Sources.Where(Settles).Select(x => (Source: x, Energy: 216000 * (CollectionExtensions.GetValueOrDefault(b.Sums[0], x.Block) - CollectionExtensions.GetValueOrDefault(a.Sums[0], x.Block)))).ToArray() : [];
				var assemblers = p.Production.Where(x => !x.Refinery).Select(x => x.Block).ToHashSet();
				return new()
				{
					all = all, stocks = stocks, Swings = swings, fuels = fuels,
					burnt = burnt,
					ends = b.Ends, Even = a.Ends.AsSpan().SequenceEqual(b.Ends),
					stores = b.Linear.Select((v, i) => v - a.Linear[i]).ToArray(),
					sums = b.Sums.Select((sum, i) => sum.Where(x => i != Snapshot.Units || !assemblers.Contains(x.Key))
						.ToDictionary(x => x.Key, x => x.Value - CollectionExtensions.GetValueOrDefault(a.Sums[i], x.Key))).ToArray(),
					fuel = b.Fuel.ToDictionary(x => x.Key, x => x.Value - CollectionExtensions.GetValueOrDefault(a.Fuel, x.Key)),
				};
			}

			internal bool Same(Change other) => Swings == other.Swings
				&& stocks.Keys.Union(other.stocks.Keys).Where(k => !Swings || !fuels.Contains(k.Item)).All(k => Near((double)CollectionExtensions.GetValueOrDefault(stocks, k), (double)CollectionExtensions.GetValueOrDefault(other.stocks, k), 1e-9))
				&& (Swings || Near(stores, other.stores))
				&& sums.Zip(other.sums).Where((_, i) => !Swings || i == Snapshot.Units).All(s => s.First.Keys.Union(s.Second.Keys)
					.All(k => Near(CollectionExtensions.GetValueOrDefault(s.First, k), CollectionExtensions.GetValueOrDefault(s.Second, k), 1e-9)));

			internal Change Total(double[] of)
			{
				var total = (Change)MemberwiseClone();
				total.power = of; total.stores = (double[])stores.Clone(); total.burnt = [.. burnt]; total.stocks = new(stocks); total.fuel = new(fuel);
				total.sums = sums.Select(s => new Dictionary<long, double>(s)).ToArray();
				return total;
			}
			internal bool SamePower(Change other, double[] of) => Near(power, of) && ends.AsSpan().SequenceEqual(other.ends);
			internal void Include(Change other)
			{
				Periods++;
				for (int i = 0; i < stores.Length; i++) stores[i] += other.stores[i];
				for (int i = 0; i < burnt.Length; i++) burnt[i].Energy += other.burnt[i].Energy;
				for (int i = 0; i < sums.Length; i++) foreach (var x in other.sums[i]) Accumulate(sums[i], x.Key, x.Value);
				foreach (var x in other.fuel) Accumulate(fuel, x.Key, x.Value);
				foreach (var x in other.stocks) if (fuels.Contains(x.Key.Item)) Accumulate(stocks, x.Key, x.Value);
			}
			/// <summary>This period with the uneven rates from <paramref name="total"/>, on the safe side.</summary>
			internal Change WithMean(Change total, OfflineProfile p)
			{
				var change = (Change)MemberwiseClone(); double count = total.Periods;
				double Safe(double v) => v / count * (v > 0 ? 1 - Margin : 1 + Margin);
				// A full battery stands still, unless sun and reactors can't carry the load: then it drains, slowly at first.
				// With none of them full they drain evenly: no margin, or they would run out too early.
				bool uneven = p.Storage.Any(x => Rests(x, x.Amount));
				change.stores = total.stores.Select((v, i) => i >= p.Storage.Count ? stores[i] : Rests(p.Storage[i], p.Storage[i].Amount) && v > -Band(p.Storage[i]) / 12 ? 0
					: p.Storage[i].Kind == "Battery" && !uneven ? v / count : Safe(v)).ToArray();
				change.burnt = total.burnt.Select(x => (x.Source, x.Energy / count)).ToArray();
				change.sums = total.sums.Select((sum, i) => i == Snapshot.Units ? sums[i] : sum.ToDictionary(x => x.Key, x => x.Value / count)).ToArray();
				change.stocks = stocks.Where(x => !fuels.Contains(x.Key.Item)).Concat(total.stocks.Where(x => fuels.Contains(x.Key.Item))
					.Select(x => new KeyValuePair<(int, string), decimal>(x.Key, (decimal)Safe((double)x.Value)))).ToDictionary(x => x.Key, x => x.Value);
				change.fuel = burnt.SelectMany(x => x.Source.Fuel.Select(f => (Key: (x.Source.Block, f.Item), Used: f.Amount * (decimal)(change.burnt.First(y => y.Source == x.Source).Energy * (1 + ReactorMargin)))))
					.Concat(total.fuel.Where(x => burnt.All(y => y.Source.Block != x.Key.Item1)).Select(x => (x.Key, Used: x.Value / (decimal)count))).ToDictionary(x => x.Key, x => x.Used);
				return change;
			}

			/// <summary>The energy of a reactor whose fuel <see cref="Apply"/> took, in MWh.</summary>
			internal double Paid(OfflineSource source, double count) => burnt.FirstOrDefault(x => x.Source == source).Energy * count / 216000;

			private static bool Burn(OfflineProfile p, OfflineSource source, double energy)
			{
				if (energy <= 0) return true;
				foreach (var fuel in source.Fuel)
				{
					decimal debit = (decimal)(energy * (1 + ReactorMargin)) * fuel.Amount;
					if (Available(p, fuel) < debit) return false;
					Transfer(p, fuel, -debit);
				}
				return true;
			}

			/// <summary>How many periods fit before a stock, a cargo, a battery, a timer or a queue ends. Only an estimate
			/// that saves attempts: the period after the jump is what decides.</summary>
			internal double Longest(OfflineProfile p, Snapshot now, OfflineRecipe[] choice, double[] rate, double period, double duration)
			{
				double count = Math.Floor((duration - now.Elapsed + Close) / period) - 1;
				void Until(double room, double speed) { if (speed > 1e-12) count = Math.Min(count, Math.Floor(room / speed) - 1); }
				var volume = new Dictionary<int, (decimal Volume, decimal Mass)>();
				foreach (var x in all)
				{
					Until((double)now.Stocks[x.Key], -(double)x.Value);
					var item = p.Items[x.Key.Item]; var v = CollectionExtensions.GetValueOrDefault(volume, x.Key.Inventory);
					volume[x.Key.Inventory] = (v.Volume + x.Value * item.Volume, v.Mass + x.Value * item.Mass);
				}
				foreach (var x in stocks) Until((double)CollectionExtensions.GetValueOrDefault(now.Stocks, x.Key), -(double)x.Value);
				foreach (var (source, energy) in burnt) foreach (var fuel in source.Fuel) Until((double)Available(p, fuel), energy * (1 + ReactorMargin) * (double)fuel.Amount);
				foreach (var (i, v) in volume)
				{
					Until((double)(p.Inventories[i].MaxVolume - Volume(p, i)), (double)v.Volume);
					Until((double)(p.Inventories[i].MaxMass - Mass(p, i)), (double)v.Mass);
				}
				for (int i = 0; i < stores.Length; i++)
				{
					Until(i < p.Storage.Count && Rests(p.Storage[i], now.Linear[i]) ? now.Linear[i] - p.Storage[i].Capacity + Band(p.Storage[i])
						: i < p.Storage.Count ? now.Linear[i] - 4 * Band(p.Storage[i]) : now.Linear[i], -stores[i]);
					if (i < p.Storage.Count) Until(p.Storage[i].Capacity - Band(p.Storage[i]) - now.Linear[i], stores[i]);
				}
				for (int i = 0; i < choice.Length; i++)
					if (choice[i] != null && !p.Production[i].Refinery && !p.Production[i].Repeat)
						Until((double)p.Production[i].Queue.First(q => q.Recipe == choice[i].Id && q.Amount >= 1).Amount - 1, rate[i] * period);
				foreach (var production in p.Production.Where(x => x.Enabled))
				foreach (var recipe in production.Recipes)
				{
					decimal units = production.Refinery ? 0.000001m : 1m;
					int k = Missing(p, recipe, units);
					if (k < 0 || k == recipe.Inputs.Count) continue;
					decimal gain = 0;
					foreach (var x in all) if (x.Key.Item == recipe.Inputs[k].Item && Enumerable.Contains(recipe.Inputs[k].Inventories, x.Key.Inventory)) gain += x.Value;
					Until((double)(recipe.Inputs[k].Amount * units - Available(p, recipe.Inputs[k])), (double)gain);
				}
				return count;
			}

			internal bool Apply(OfflineProfile p, OfflineResult result, OfflineRecipe[] choice, double[] rate, double period, double count)
			{
				decimal times = (decimal)count;
				foreach (var x in stocks) if (x.Value < 0 && Amount(p.Inventories[x.Key.Inventory], x.Key.Item) + x.Value * times < 0) return false;
				foreach (var x in stocks) Add(p.Inventories[x.Key.Inventory], x.Key.Item, x.Value * times);
				foreach (var (source, energy) in burnt) if (!Burn(p, source, energy * count)) return false;
				for (int i = 0; i < choice.Length; i++)
				{
					var production = p.Production[i];
					if (choice[i] == null || production.Refinery) continue;
					double progress = production.Progress + rate[i] * period * count, units = Math.Floor(progress + Epsilon);
					production.Progress = Math.Max(0, progress - units);
					if (units == 0) continue;
					var queued = production.Queue.First(q => q.Recipe == choice[i].Id && q.Amount >= 1);
					// A repeated queue of one recipe stays as it is.
					if (production.Repeat ? production.Queue.Any(q => q.Recipe != queued.Recipe) : queued.Amount <= (decimal)units) return false;
					if (!RecipeTransaction(p, choice[i], (decimal)units, true)) return false;
					if (!production.Repeat) queued.Amount -= (decimal)units;
					Accumulate(result.ProductionUnits, production.Block, units);
				}
				for (int i = 0; i < p.Inventories.Count; i++)
					if (Volume(p, i) > p.Inventories[i].MaxVolume && stocks.Any(x => x.Key.Inventory == i && x.Value > 0)
						|| Mass(p, i) > p.Inventories[i].MaxMass && stocks.Any(x => x.Key.Inventory == i && x.Value > 0)) return false;
				foreach (var zone in p.Upkeep.Where(z => z.Enabled && z.Exists))
				{
					if (zone.ActivationRemainingFrames > Epsilon) return false;
					double used = period * count - zone.RemainingFrames, chips = used < 0 ? 0 : Math.Floor(used / zone.PeriodFrames) + 1;
					zone.RemainingFrames += chips * zone.PeriodFrames - period * count;
					if (chips == 0) continue;
					decimal amount = zone.Chips.Amount * (decimal)chips;
					if (Available(p, zone.Chips) < amount) return false;
					Transfer(p, zone.Chips, -amount);
					Accumulate(result.UpkeepConsumed, zone.Block, amount);
				}
				var linear = Snapshot.LinearOf(p);
				for (int i = 0; i < linear.Length; i++)
				{
					double least = i < p.Storage.Count ? 0 : -1; // a reactor's Tier2 timer is -1 once it has run out
					linear[i] += stores[i] * count;
					if (linear[i] < least - Close) return false;
					linear[i] = Math.Max(least, linear[i]);
				}
				Snapshot.SetLinear(p, linear);
				var totals = Snapshot.SumsOf(result);
				for (int i = 0; i < sums.Length; i++) foreach (var x in sums[i]) Accumulate(totals[i], x.Key, x.Value * count);
				foreach (var x in fuel)
				{
					if (!result.ProducerFuelConsumed.TryGetValue(x.Key.Item1, out var consumed)) result.ProducerFuelConsumed[x.Key.Item1] = consumed = [];
					Accumulate(consumed, x.Key.Item2, x.Value * times);
				}
				return true;
			}
		}

		/// <summary>The first input a recipe lacks, the number of inputs if only its output doesn't fit, or -1.</summary>
		private static int Missing(OfflineProfile p, OfflineRecipe recipe, decimal units)
		{
			for (int i = 0; i < recipe.Inputs.Count; i++) if (Available(p, recipe.Inputs[i]) < recipe.Inputs[i].Amount * units) return i;
			return CanMake(p, recipe, units) ? -1 : recipe.Inputs.Count;
		}

		private sealed class Snapshot
		{
			internal const int Units = 4;
			internal readonly double Elapsed;
			internal readonly bool Swings;
			internal readonly int[] Flags; // equal in each period
			internal readonly int[] Ends; // which tanks and engines are full or empty, how many stacks of fuel each inventory has
			internal readonly double[] Phases, Linear; // equal in each period; growing by the same in each
			internal readonly Dictionary<(int Inventory, string Item), decimal> Stocks = new();
			internal readonly Dictionary<long, double>[] Sums;
			internal readonly Dictionary<(long, string), decimal> Fuel;
			private readonly decimal[][] stacks;
			private readonly (double Amount, double Elapsed, double Accounted, bool Full, bool Sampling, bool Transferring)[] storage;
			private readonly (double Elapsed, double Tier2, double Tick, bool Producing)[] sources;
			private readonly bool[] powered;
			private readonly double[] charged;
			private readonly (double Progress, OfflineQueue[] Queue)[] production;
			private readonly (bool Enabled, bool Exists, double Remaining, double Activation)[] zones;
			private readonly Dictionary<long, decimal> upkeep;
			private readonly double resourceFrame;

			internal Snapshot(OfflineProfile p, OfflineResult result, double elapsed, double[] charged, bool estimates)
			{
				Elapsed = elapsed; Swings = SteadyJump.Swings(p, estimates); this.charged = [.. charged];
				for (int i = 0; i < p.Inventories.Count; i++)
					foreach (var stack in p.Inventories[i].Stacks) Accumulate(Stocks, (i, stack.Item), stack.Amount);
				stacks = p.Inventories.Select(i => i.Stacks.Select(s => s.Amount).ToArray()).ToArray();
				storage = p.Storage.Select(s => (s.Amount, s.ElapsedFrames, s.AccountedEnergy, s.Full, s.Sampling, s.Transferring)).ToArray();
				sources = p.Sources.Select(s => (s.FuelElapsedFrames, s.FuelTier2AfterFrames, s.FuelTickFrames, s.Producing)).ToArray();
				powered = p.Sinks.Select(s => s.Powered).ToArray();
				production = p.Production.Select(x => (x.Progress, x.Queue.Select(Copy).ToArray())).ToArray();
				zones = p.Upkeep.Select(z => (z.Enabled, z.Exists, z.RemainingFrames, z.ActivationRemainingFrames)).ToArray();
				upkeep = new(result.UpkeepConsumed);
				resourceFrame = p.ResourceFrameRemaining;
				Linear = LinearOf(p);
				var fuels = FuelsOf(p);
				Ends = [.. p.Storage.Select(s => Rests(s, s.Amount) ? 0 : s.Amount <= Epsilon ? 1 : s.Amount >= s.Capacity - Epsilon ? 2 : 0),
					.. p.Inventories.Select(i => i.Stacks.Count(s => s.Amount > 0.000001m && fuels.Contains(s.Item)))];
				Phases = [resourceFrame, .. storage.SelectMany(s => new[] { s.Elapsed, s.Accounted }), .. sources.SelectMany(s => new[] { Swings ? 0 : s.Elapsed, s.Tick })];
				Flags = [.. p.Storage.Select(s => Rests(s, s.Amount) ? 8 : (s.Full ? 1 : 0) + (s.Sampling ? 2 : 0) + (s.Transferring ? 4 : 0)), .. sources.Select(s => s.Producing ? 1 : 0),
					.. powered.Select(v => v ? 1 : 0), .. zones.Select(z => (z.Enabled ? 1 : 0) + (z.Exists ? 2 : 0) + (z.Activation > Epsilon ? 4 : 0)),
					.. p.Production.SelectMany(x => x.Recipes.Select(r => Missing(p, r, x.Refinery ? 0.000001m : 1m)))];
				Sums = SumsOf(result).Select(s => new Dictionary<long, double>(s)).ToArray();
				Fuel = result.ProducerFuelConsumed.SelectMany(x => x.Value.Select(f => (Key: (x.Key, f.Key), f.Value))).ToDictionary(x => x.Key, x => x.Value);
			}

			internal static HashSet<string> FuelsOf(OfflineProfile p) => p.Sources.SelectMany(x => x.Fuel).Select(m => m.Item).ToHashSet();
			internal static double[] LinearOf(OfflineProfile p) => [.. p.Storage.Select(s => s.Amount), .. p.Sources.Select(s => s.FuelTier2AfterFrames)];
			internal static void SetLinear(OfflineProfile p, double[] values)
			{
				int i = 0;
				foreach (var s in p.Storage) s.Amount = values[i++];
				foreach (var s in p.Sources) s.FuelTier2AfterFrames = values[i++];
			}
			internal static Dictionary<long, double>[] SumsOf(OfflineResult r) => [r.ProducerEnergyMWh, r.ConsumerEnergyMWh, r.StorageInputEnergyMWh, r.SolarShadowAllowanceMWh, r.ProductionUnits];
			private static OfflineQueue Copy(OfflineQueue q) => new() { Recipe = q.Recipe, Amount = q.Amount, ItemId = q.ItemId };

			internal void Restore(OfflineProfile p, OfflineResult result, double[] charged)
			{
				this.charged.CopyTo(charged, 0);
				for (int i = 0; i < stacks.Length; i++)
				{
					var inventory = p.Inventories[i];
					for (int k = 0; k < inventory.Stacks.Count; k++)
					{
						decimal amount = k < stacks[i].Length ? stacks[i][k] : 0; // an empty stack stays, as Add leaves it
						if (inventory.Stacks[k].Amount == amount) continue;
						inventory.Stacks[k].Amount = amount; inventory.Memo?.Changed(inventory.Stacks[k].Item, false);
					}
				}
				for (int i = 0; i < storage.Length; i++)
				{
					var s = p.Storage[i];
					(s.Amount, s.ElapsedFrames, s.AccountedEnergy, s.Full, s.Sampling, s.Transferring) = storage[i];
				}
				for (int i = 0; i < sources.Length; i++)
				{
					var s = p.Sources[i];
					(s.FuelElapsedFrames, s.FuelTier2AfterFrames, s.FuelTickFrames, s.Producing) = sources[i];
				}
				for (int i = 0; i < powered.Length; i++) p.Sinks[i].Powered = powered[i];
				for (int i = 0; i < production.Length; i++) { p.Production[i].Progress = production[i].Progress; p.Production[i].Queue = production[i].Queue.Select(Copy).ToList(); }
				for (int i = 0; i < zones.Length; i++)
				{
					var z = p.Upkeep[i];
					(z.Enabled, z.Exists, z.RemainingFrames, z.ActivationRemainingFrames) = zones[i];
				}
				p.ResourceFrameRemaining = resourceFrame;
				var sums = SumsOf(result);
				for (int i = 0; i < sums.Length; i++) { sums[i].Clear(); foreach (var x in Sums[i]) sums[i][x.Key] = x.Value; }
				result.ProducerFuelConsumed.Clear();
				foreach (var x in Fuel)
				{
					if (!result.ProducerFuelConsumed.TryGetValue(x.Key.Item1, out var consumed)) result.ProducerFuelConsumed[x.Key.Item1] = consumed = [];
					consumed[x.Key.Item2] = x.Value;
				}
				result.UpkeepConsumed.Clear();
				foreach (var x in upkeep) result.UpkeepConsumed[x.Key] = x.Value;
			}
		}
	}
}
