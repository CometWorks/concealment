// Copyright (c) 2026 CometWorks. Extracted from Cluster (MIT origin).
// See ServerPlugin/Accounting/LICENSE and NOTICE for the retained permission notice.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Concealment.Accounting;

/// <summary>Piecewise constant, stock-limited resource and production model. Only detached profiles
/// are mutated. Applying the result is a separate validated, transactional object-builder operation.</summary>
internal static partial class OfflineModel
{
	private const double Epsilon = 1e-8;
	// .NET 10 System.Text.Json writes 2^-25 as 2.980232238769531E-08, which reads back one ulp low.
	// A saved allowance of exactly 5 % then exceeds its curve by a rounding error (SE-1151).
	private const double ShadowRounding = 1e-12;
	internal const string Electricity = "MyObjectBuilder_GasProperties/Electricity";

	// Past this many events a model fails, and its group is woken uncompensated (SE-1151).
	internal const int EventLimit = 2_000_000;

	/// <summary><paramref name="maxEvents"/> (SE-1096, offline.compensateMaxEvents) bounds the work like
	/// <paramref name="maxFrames"/> bounds the time: the model stops at the event boundary it reached, the result is
	/// Capped with the Frames simulated, and the rest of the interval is forfeited. Past <see cref="EventLimit"/> it fails.
	/// <paramref name="maxSeconds"/> (SE-3421) bounds the time the model itself takes, in the same way.
	/// After <paramref name="exactSeconds"/> fuel is estimated, so that a base with full batteries can jump ahead as well (see SteadyJump).</summary>
	internal static OfflineResult Simulate(OfflineProfile profile, long wakeFrame, long maxFrames, int maxEvents = int.MaxValue, double maxSeconds = double.PositiveInfinity, double exactSeconds = double.PositiveInfinity)
	{
		Validate(profile);
		if (maxEvents < 1) throw new InvalidDataException("Offline event budget must be positive");
		profile.Index = new(profile);
		try { return Run(profile, wakeFrame, maxFrames, maxEvents, maxSeconds, exactSeconds); }
		finally { ModelIndex.Release(profile); }
	}

	private static OfflineResult Run(OfflineProfile profile, long wakeFrame, long maxFrames, int maxEvents, double maxSeconds, double exactSeconds)
	{
		long started = Stopwatch.GetTimestamp();
		var index = profile.Index;
		if (wakeFrame < profile.SimulatedThrough || maxFrames < 0) throw new InvalidDataException("Offline clock moved backwards");
		string migration = null;
		if (profile.Schema == 1)
		{
			// Immutable unpaid Finals retain native rates/stocks/phases and raw frame
			// addresses. Only their erroneous clock discriminator needs migration.
			migration = profile.ClockFrameSeconds == .016 ? "schema1-0.016-to-native-frame" : "schema1-native-frame";
			profile.Schema = OfflineProfile.CurrentSchema;
			profile.ClockFrameSeconds = 1.0 / 60;
		}
		long requested = wakeFrame - profile.SimulatedThrough;
		long frames = Math.Min(requested, maxFrames);
		if (frames > 0 && profile.Schema == OfflineProfile.ClusterSchema && profile.SunPeriodFrames > 0 && profile.Sources.Any(s => s.Curve is { Length: > 1 })
			&& (profile.SunPath == null || profile.SunPath.Epoch != profile.ClockEpoch || profile.SunPath.From != profile.SimulatedThrough
				|| profile.SunPath.Through != checked(profile.SimulatedThrough + frames)))
			throw new InvalidDataException("Exact native-work/sun path is required before environmental simulation");
		double engineFramesPerClockFrame = profile.ClockFrameSeconds * 60;
		double duration = frames * engineFramesPerClockFrame;
		var result = new OfflineResult { Group = profile.Group, FromFrame = profile.SimulatedThrough, Frames = frames,
			CompensatedTo = wakeFrame, Confidence = profile.Confidence, Capped = requested > frames, ClockMigration = migration,
			ClockDomain = profile.ClockDomain, ClockEpoch = profile.ClockEpoch, ClockGeneration = profile.ClockGeneration };
		var before = Totals(profile);
		double energy = profile.Storage.Where(s => s.Kind is "Battery" or "Jump").Sum(s => s.Amount);
		if (profile.Creative)
		{
			foreach (var store in profile.Storage) store.Amount = store.Capacity;
			profile.SimulatedThrough = wakeFrame;
			result.EnergyDelta = profile.Storage.Where(s => s.Kind is "Battery" or "Jump").Sum(s => s.Amount) - energy;
			return result;
		}
		double elapsed = 0;
		// Native H2 UpdateCapacity can retain one intake step above nameplate.
		// Preserve that already-paid stock without ever increasing the overfill.
		var storageCeilings = profile.Storage.Select(s => Math.Max(s.Capacity, s.Amount)).ToArray();
		var inventories = profile.Inventories;
		var poweredSources = profile.Sources.Select((source, index) => (Source: source, Index: index))
			.Where(s => s.Source.PowerSink >= 0 && s.Source.IdlePower >= 0).GroupBy(s => s.Source.PowerSink).ToArray();
		bool singleFeedbackStep = false;
		var cycles = new StorageCycles(profile);
		var steady = new SteadyJump(profile, result, duration);
		while (true)
		{
			double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
			bool outOfTime = seconds >= maxSeconds;
			steady.Estimates = seconds >= exactSeconds;
			if (steady.Estimates && result.Confidence == "Exact") result.Confidence = "Approximate";
			if (result.Events >= maxEvents || outOfTime)
			{
				steady.Drop(ref elapsed);
				result.OutOfTime = outOfTime;
				result.Frames = (long)Math.Floor(elapsed / engineFramesPerClockFrame + Epsilon);
				result.Capped = true;
				break;
			}
			if (++result.Events > EventLimit) throw new InvalidDataException("Offline event budget exceeded; no partial result may be applied");
			var choice = profile.Production.Select(p => Select(profile, p)).ToArray();
			double[] required = profile.Sinks.Select(s => s.Required).ToArray();
			foreach (var zone in profile.Upkeep.Where(z => z.PowerSink >= 0))
				required[zone.PowerSink] = zone.Enabled && zone.Exists && zone.ActivationRemainingFrames <= Epsilon ? zone.OperationalPower : zone.IdlePower;
			for (int i = 0; i < choice.Length; i++)
			{
				var production = profile.Production[i];
				// MyAssembler.UpdateProduction requests working power whenever its queue
				// exists, including MissingItems/InventoryFull. Throughput is a separate gate.
				bool wantsPower = production.Enabled && (production.Refinery ? choice[i] != null : production.Queue.Count > 0);
				if (production.PowerSink >= 0) required[production.PowerSink] = !production.Enabled ? 0 : wantsPower ? production.OperationalPower : production.IdlePower;
			}
			double address = profile.SimulatedThrough + elapsed / engineFramesPerClockFrame;
			double angleFrame = profile.SunPath != null ? profile.SunPath.Angle(profile, address)
				: profile.SunFrame + (profile.SimulatedThrough - profile.FrozenFrame) + elapsed / engineFramesPerClockFrame;
			double[] maximum = profile.Sources.Select(s => Maximum(profile, s, angleFrame)).ToArray();
			double[] input = new double[required.Length], output = new double[maximum.Length], charging = new double[profile.Storage.Count];
			bool[] workingStorage = profile.Storage.Select(s => s.Enabled).ToArray();
			FeedbackCycle feedback = null;
			if (profile.Sources.Any(s => s.PowerFeedback))
			{
				feedback = AllocateFeedback(profile, required, maximum, input, output, charging,
					singleFeedbackStep || profile.ResourceFrameRemaining < 1 - Epsilon);
			}
			else
			{
				// Electricity and gas are coupled through generators/engines/farms. Iterate their power gate;
				// monotone disabling prevents an unpowered generator from supplying its own bootstrap energy.
				int powerPasses = 3 * profile.Sources.Count + profile.Storage.Count + 2;
				for (int pass = 0; pass < powerPasses; pass++)
				{
					Allocate(profile, required, maximum, input, output, charging, workingStorage);
					bool demandChanged = false;
					foreach (var ports in poweredSources)
					{
						// Oxygen and hydrogen share one producer and one power sink. Charge
						// operational draw only while at least one gas is actually delivered.
						double demand = ports.Any(s => output[s.Index] > Epsilon)
							? ports.Max(s => s.Source.OperationalPower) : ports.Max(s => s.Source.IdlePower);
						if (Math.Abs(required[ports.Key] - demand) > Epsilon) { required[ports.Key] = demand; demandChanged = true; }
					}
					// Reallocate at the new draw before testing a source's electrical gate.
					if (demandChanged)
					{
						if (pass == powerPasses - 1) throw new InvalidDataException("Coupled resource allocation did not settle");
						continue;
					}
					bool changed = false;
					for (int i = 0; i < maximum.Length; i++)
					{
						int sink = profile.Sources[i].PowerSink;
						if (maximum[i] > 0 && !Powered(profile, sink, required, input)) { maximum[i] = 0; changed = true; }
					}
					for (int i = 0; i < workingStorage.Length; i++)
					{
						int sink = profile.Storage[i].PowerSink;
						if (workingStorage[i] && !Powered(profile, sink, required, input)) { workingStorage[i] = false; changed = true; }
					}
					if (!changed) break;
					if (pass == powerPasses - 1) throw new InvalidDataException("Coupled resource allocation did not settle");
				}
			}

			// Working state and chip renewal use the SAME allocated electricity as production.
			// Losing power removes the bubble and pauses its paid credit; recovery recreates it
			// with vanilla's activation delay. Neither transition switches the functional block off.
			if (UpdateZones(profile, required, input, result, steady.Assembled)) { cycles.Reset(); continue; }
			if (elapsed + Epsilon >= duration)
			{
				if (!steady.Unconfirmed) break;
				steady.Drop(ref elapsed); continue;
			}
			// Only a fast closed feedback cycle aliases the native storage sampler. Keep
			// steady flow on the existing integral; finish any timer interval a cycle entered.
			if (feedback?.Cycling == true)
				foreach (var store in profile.Storage.Where(s => s.TickFrames > 0 && !s.Creative)) store.Sampling = true;
			// Near full, native Auto charging/discharging switches on Update100 and
			// rounds stored power to float. A continuous equilibrium invents a tiny
			// steady recharge demand and loses the reactor's sampled fuel cost.
			for (int i = 0; i < profile.Storage.Count; i++)
			{
				var store = profile.Storage[i];
				if (!store.Creative && store.Kind == "Battery" && store.Mode == 0 && store.TickFrames > 0 && store.Enabled
					&& (store.Full || store.Capacity - store.Amount < store.MaxInput / 2160)
					&& (charging[i] > Epsilon || index.SourcesOf[i].Any(j => output[j] > Epsilon))) store.Sampling = true;
			}
			// NPC creative batteries ignore delivered power. Auto/Recharge refill on
			// their real Update100 phase even without input; Discharge never refills.
			foreach (var store in profile.Storage.Where(s => s.Creative))
				store.Sampling = store.Enabled && store.Mode != 2 && store.Amount < store.Capacity;

			var changes = new Dictionary<(int Inventory, string Item), decimal>();
			var storageRate = new double[profile.Storage.Count];
			var productionRate = new double[profile.Production.Count];
			for (int i = 0; i < output.Length; i++)
			{
				var source = profile.Sources[i];
				if (source.Storage >= 0) storageRate[source.Storage] -= output[i] * source.StorageCost;
				if (source.FuelTickFrames == 0)
					foreach (var fuel in source.Fuel) Change(profile, changes, fuel, -(decimal)output[i] * fuel.Amount);
			}
			for (int i = 0; i < storageRate.Length; i++)
			{
				var store = profile.Storage[i];
				storageRate[i] += charging[i] * store.InputConversion - store.LeakPerFrame;
				if (store.Kind == "Battery" && storageRate[i] > 0) storageRate[i] *= store.RechargeEfficiency;
				if (store.Sampling || store.Creative) storageRate[i] = 0;
			}
			double step = duration - elapsed, sunEnd = double.PositiveInfinity;
			// SE-3421: while estimating, the reactors settle together, and so do the batteries.
			double Together(double frames) => frames - Mod(elapsed + Epsilon, frames) + Epsilon;
			double together = Together(SteadyJump.SettleFrames);
			for (int i = 0; i < profile.Sources.Count; i++)
			{
				var source = profile.Sources[i];
				if (source.FuelTickFrames <= 0) continue;
				if (maximum[i] > 0) step = Math.Min(step, steady.Estimates ? together : Math.Max(1, source.FuelTickFrames - source.FuelElapsedFrames));
				if (source.FuelTier2AfterFrames > Epsilon) step = Math.Min(step, source.FuelTier2AfterFrames);
			}
			if (profile.SunPeriodFrames > 0 && profile.Sources.Any(s => s.Curve is { Length: > 1 }))
			{
				sunEnd = profile.Sources.Where(s => s.Curve is { Length: > 1 }).Min(source =>
				{
					if (profile.SunPath != null) return profile.SunPath.UntilBinChange(profile, address, source.Curve.Length);
					double position = SunPosition(angleFrame, profile.SunPeriodFrames, source.Curve.Length);
					return (Math.Floor(position) + 1 - position) * (profile.SunPeriodFrames / source.Curve.Length) * engineFramesPerClockFrame;
				});
				step = Math.Min(step, sunEnd);
				sunEnd += elapsed;
			}
			foreach (var zone in profile.Upkeep.Where(z => z.Enabled && z.Exists))
				step = Math.Min(step, Math.Max(Epsilon, zone.ActivationRemainingFrames > Epsilon ? zone.ActivationRemainingFrames : zone.RemainingFrames));
			// A repeated storage cycle is valid only inside this fuel/tier/sun/zone/end
			// interval. Every boundary itself still runs through ordinary settlement.
			double cycleBoundary = elapsed + step;
			foreach (var store in profile.Storage.Where(s => s.Sampling && s.Enabled))
				step = Math.Min(step, Math.Min(steady.Estimates ? Together(store.TickFrames) : double.PositiveInfinity, Math.Max(1, store.TickFrames - store.ElapsedFrames)));
			for (int i = 0; i < choice.Length; i++)
			{
				var production = profile.Production[i];
				var recipe = choice[i];
				double duty = production.PowerSink < 0 ? 1 : feedback?.PoweredFraction[production.PowerSink]
					?? (Powered(profile, production.PowerSink, required, input) ? 1 : 0);
				if (recipe == null || duty <= Epsilon) { choice[i] = null; continue; }
				productionRate[i] = recipe.UnitsPerFrame * duty;
				if (production.Refinery)
				{
					foreach (var material in recipe.Inputs) Change(profile, changes, material, -(decimal)productionRate[i] * material.Amount);
					foreach (var material in recipe.Outputs) Change(profile, changes, material, (decimal)productionRate[i] * material.Amount);
				}
				else step = Math.Min(step, Math.Max(Epsilon, (1 - production.Progress) / productionRate[i]));
			}
			// Revisit an infeasible recipe when upstream flow supplies ingredients or frees output
			// room. Exact single-material thresholds are events; shared/atomic capacity interactions
			// are rechecked within one captured engine production tick, rather than a whole offline span.
			// SE-1096: a material's rate adds only the inventories that have a change; the others added 0m, which
			// changes neither the value nor the decimal scale.
			var changesByItem = new Dictionary<string, Dictionary<int, decimal>>();
			foreach (var change in changes)
			{
				if (!changesByItem.TryGetValue(change.Key.Item, out var byInventory)) changesByItem[change.Key.Item] = byInventory = [];
				byInventory[change.Key.Inventory] = change.Value;
			}
			foreach (var production in profile.Production.Where(p => p.Enabled))
			foreach (var recipe in production.Recipes.Where(r => !CanMake(profile, r, production.Refinery ? 0.000001m : 1m)))
			{
				decimal units = production.Refinery ? 0.000001m : 1m;
				bool starved = false; double filled = 0;
				foreach (var material in recipe.Inputs)
				{
					decimal rate = 0;
					if (changesByItem.TryGetValue(material.Item, out var byInventory))
						foreach (int i in material.Inventories) if (byInventory.TryGetValue(i, out decimal value)) rate += value;
					decimal missing = material.Amount * units - Available(profile, material);
					if (missing > 0 && rate > 0)
					{
						double wait = (double)(missing / rate);
						// A bit more only where rounding would leave it short: whole frames stay whole.
						filled = Math.Max(filled, (decimal)wait * rate < missing ? wait + Epsilon : wait);
					}
					else if (missing > 0) { starved = true; break; }
				}
				// SE-3421: without an ingredient that nothing brings, the recipe stays infeasible for the whole step, whatever
				// the others do. Rechecking it each production tick only made more steps.
				if (starved) continue;
				// Nor does it start before the last missing ingredient is there.
				if (filled > 0) step = Math.Min(step, filled);
				else if (recipe.Outputs.Any(m => changes.Any(c => c.Value < 0 && Enumerable.Contains(m.Inventories, c.Key.Inventory)))) step = Math.Min(step, Math.Max(1, production.TickFrames));
			}
			foreach (var change in changes)
				if (change.Value < 0)
				{
					double lasts = (double)(Amount(inventories[change.Key.Inventory], change.Key.Item) / -change.Value);
					step = Math.Min(step, lasts > 0 ? lasts : Epsilon); // a rest below decimal's last digit is used up
				}
			var fillRates = new Dictionary<int, (decimal Volume, decimal Mass)>();
			foreach (var change in changes)
			{
				var item = profile.Items[change.Key.Item];
				ref var rate = ref CollectionsMarshal.GetValueRefOrAddDefault(fillRates, change.Key.Inventory, out _);
				rate.Volume += change.Value * item.Volume; rate.Mass += change.Value * item.Mass;
			}
			foreach (var (i, (volumeRate, massRate)) in fillRates)
			{
				if (volumeRate > 0) step = Math.Min(step, (double)(Math.Max(0, inventories[i].MaxVolume - Volume(profile, i)) / volumeRate));
				if (massRate > 0) step = Math.Min(step, (double)(Math.Max(0, inventories[i].MaxMass - Mass(profile, i)) / massRate));
			}
			for (int i = 0; i < storageRate.Length; i++)
			{
				var store = profile.Storage[i];
				if (storageRate[i] > Epsilon) step = Math.Min(step, Math.Max(0, store.Capacity - store.Amount) / storageRate[i]);
				if (storageRate[i] < -Epsilon && store.Amount > Epsilon) step = Math.Min(step, store.Amount / -storageRate[i]);
				// An empty engine may fill from a powered generator/tank before it can produce power.
				if (store.Kind == "Engine" && store.Amount <= Epsilon && storageRate[i] > Epsilon) step = Math.Min(step, 1);
				// ConsumePower clears m_isFull on Update100; near full, required input also varies
				// with the remaining gap. Neither state can be held for an hour-long segment.
				if (store.Kind == "Battery" && store.Mode != 2 && (store.Full && storageRate[i] < -Epsilon
					|| !store.Full && store.Capacity - store.Amount < store.MaxInput / 2160)) step = Math.Min(step, 100);
				// SE-1096: the step ends on the first whole frame inside that near-full band, so the rules above apply from
				// there. A sun-run start every 61 frames used to stop the step close to it; a sun bin lasts 6,250 frames.
				if (store.Kind == "Battery" && store.Mode != 2 && !store.Full && storageRate[i] > Epsilon && store.Capacity - store.Amount >= store.MaxInput / 2160)
					step = Math.Min(step, Math.Max(1, Math.Ceiling((store.Capacity - store.Amount - store.MaxInput / 2160) / storageRate[i])));
			}
			step = Math.Min(step, steady.Left(elapsed));
			if (feedback != null)
			{
				if (feedback.Period > 1 && step + Epsilon < feedback.Period)
				{
					// A stock/timer/end boundary cuts the period. Replay its first native
					// phase instead of spreading a fractional duty cycle across that boundary.
					singleFeedbackStep = true;
					continue;
				}
				step = feedback.Period > 1 ? Math.Floor((step + Epsilon) / feedback.Period) * feedback.Period
					: feedback.Steady ? step : Math.Min(step, profile.ResourceFrameRemaining);
			}
			if (!double.IsFinite(step) || step <= 0) throw new InvalidDataException("Offline model made no progress; refusing partial compensation");
			for (int i = 0; i < output.Length; i++)
			{
				var source = profile.Sources[i];
				if (index.ElectricSource[i]) Accumulate(result.ProducerEnergyMWh, source.Block, output[i] * step / 216000);
				if (source.ShadowAllowance != null)
				{
					int bin = SunBin(profile, source, angleFrame);
					double raw = source.Curve[bin], extra = ShadowAllowance(source, bin);
					if (extra > 0) Accumulate(result.SolarShadowAllowanceMWh, source.Block, output[i] * extra / (raw + extra) * step / 216000);
				}
				if (source.FuelTickFrames == 0)
					foreach (var fuel in source.Fuel)
					{
						if (!result.ProducerFuelConsumed.TryGetValue(source.Block, out var consumed)) result.ProducerFuelConsumed[source.Block] = consumed = [];
						Accumulate(consumed, fuel.Item, (decimal)(output[i] * step) * fuel.Amount);
					}
			}
			for (int i = 0; i < input.Length; i++)
				if (index.ElectricSink[i]) Accumulate(result.ConsumerEnergyMWh, profile.Sinks[i].Block, input[i] * step / 216000);
			for (int i = 0; i < charging.Length; i++)
				if (index.ElectricStorage[i]) Accumulate(result.StorageInputEnergyMWh, profile.Storage[i].Block, charging[i] * step / 216000);
			foreach (var change in changes) Add(inventories[change.Key.Inventory], change.Key.Item, change.Value * (decimal)step);
			for (int i = 0; i < profile.Sources.Count; i++)
			{
				var source = profile.Sources[i];
				if (source.FuelTickFrames <= 0) continue;
				// Native zero is an inactive timer, not a scheduled Tier2 transition.
				if (source.FuelTier2AfterFrames > 0)
				{
					source.FuelTier2AfterFrames = Math.Max(0, source.FuelTier2AfterFrames - step);
					if (source.FuelTier2AfterFrames <= Epsilon)
					{ source.FuelTickFrames = source.FuelTier2TickFrames; source.FuelTier2AfterFrames = -1; }
				}
				if (maximum[i] <= 0) continue; // Native timer pauses without working fuel.
				source.FuelElapsedFrames += step;
				if (steady.Estimates ? step + Epsilon < together : source.FuelElapsedFrames + Epsilon < source.FuelTickFrames) continue;
				cycles.Reset(); // even a zero-output settlement resets the native timer
				// MyReactor consumes the last distributed output times the whole timer,
				// not the integral of all outputs since its previous settlement.
				double settlement = steady.Settlement(i, (feedback?.SettlementOutput[i] ?? output[i]) * source.FuelElapsedFrames);
				if (settlement > 0) foreach (var fuel in source.Fuel)
				{
					decimal debit = Math.Min(Available(profile, fuel), Math.Max(.000001m,
						decimal.Round((decimal)settlement * fuel.Amount, 6, MidpointRounding.AwayFromZero)));
					Transfer(profile, fuel, -debit, steady.Settled);
					if (!result.ProducerFuelConsumed.TryGetValue(source.Block, out var consumed)) result.ProducerFuelConsumed[source.Block] = consumed = [];
					consumed[fuel.Item] = CollectionExtensions.GetValueOrDefault(consumed, fuel.Item) + debit;
				}
				source.FuelElapsedFrames = 0;
			}
			for (int i = 0; i < storageRate.Length; i++)
			{
				var store = profile.Storage[i];
				store.Amount = Math.Clamp(store.Amount + storageRate[i] * step, 0, storageCeilings[i]);
				if (store.TickFrames > 0 && store.Enabled)
				{
					store.ElapsedFrames += step;
					bool ticked = store.ElapsedFrames + Epsilon >= store.TickFrames || steady.Estimates && step + Epsilon >= Together(store.TickFrames);
					if (!store.Sampling)
					{
						if (ticked) store.ElapsedFrames = Mod(steady.Estimates ? elapsed + step : store.ElapsedFrames, store.TickFrames);
						store.AccountedEnergy = ticked ? storageRate[i] * store.ElapsedFrames : store.AccountedEnergy + storageRate[i] * step;
					}
					else if (ticked)
					{
						double[] phaseOutput = feedback?.SettlementOutput ?? output, phaseCharging = feedback?.SettlementCharging ?? charging;
						// The sum skips other storage's sources, whose +0 terms change no partial sum.
						float delivered = (float)index.SourcesOf[i].Sum(j => phaseOutput[j]);
						float received = (float)phaseCharging[i];
						float net = store.Creative ? 3600f * (float)store.Capacity / 8f
							: store.Mode == 2 ? -delivered : store.Mode == 1 ? received : received - delivered;
						float delta = ((float)store.ElapsedFrames * (1f / 60f) * 1000f) * (net / 3600000f);
						if (net > 0) delta *= (float)store.RechargeEfficiency;
						// Replace only the cost of this native interval; its steady prefix
						// may already have been integrated before the fast cycle began.
						store.Amount = Math.Clamp((float)(store.Amount - store.AccountedEnergy) + delta, 0, store.Capacity);
						store.ElapsedFrames = store.AccountedEnergy = 0;
						store.Sampling = false;
					}
				}
				if (store.Kind == "Battery") { if (store.Amount >= store.Capacity - Epsilon) store.Full = true; else if (store.Amount < store.Capacity - Epsilon) store.Full = false; }
			}
			for (int i = 0; i < choice.Length; i++)
			{
				var production = profile.Production[i];
				var recipe = choice[i];
				if (recipe == null) continue;
				if (production.Refinery) { Accumulate(result.ProductionUnits, production.Block, productionRate[i] * step); continue; }
				production.Progress += productionRate[i] * step;
				if (production.Progress < 1 - Epsilon) continue;
				if (RecipeTransaction(profile, recipe, 1, true, steady.Assembled))
				{
					result.ProductionUnits[production.Block] = CollectionExtensions.GetValueOrDefault(result.ProductionUnits, production.Block) + 1;
					var queued = production.Queue.First(q => q.Recipe == recipe.Id && q.Amount >= 1);
					queued.Amount--;
					if (production.Repeat) production.Queue.Add(new() { Recipe = queued.Recipe, Amount = 1, ItemId = queued.ItemId });
					production.Queue.RemoveAll(q => q.Amount <= 0);
					production.Progress = 0;
				}
				else production.Progress = Math.Min(production.Progress, 1 - Epsilon);
			}
			foreach (var zone in profile.Upkeep.Where(z => z.Enabled && z.Exists))
				if (zone.ActivationRemainingFrames > Epsilon) zone.ActivationRemainingFrames = Math.Max(0, zone.ActivationRemainingFrames - step);
				else zone.RemainingFrames = Math.Max(0, zone.RemainingFrames - step);
			if (feedback != null && !feedback.Steady && feedback.Period == 1)
			{
				profile.ResourceFrameRemaining -= step;
				if (profile.ResourceFrameRemaining <= Epsilon)
				{
					for (int i = 0; i < profile.Sinks.Count; i++) profile.Sinks[i].Powered = feedback.NextPowered[i];
					for (int i = 0; i < profile.Sources.Count; i++) profile.Sources[i].Producing = feedback.NextProducing[i];
					for (int i = 0; i < profile.Storage.Count; i++) profile.Storage[i].Transferring = feedback.NextTransferring[i];
					profile.ResourceFrameRemaining = 1;
				}
			}
			singleFeedbackStep = false;
			elapsed += step;
			if (step != Math.Truncate(step) || elapsed + Epsilon >= cycleBoundary) cycles.Reset();
			else if (!steady.Unconfirmed) elapsed += cycles.Advance(profile, result, elapsed, cycleBoundary);
			steady.Step(ref elapsed, step, choice, productionRate, maximum, sunEnd);
		}
		profile.SimulatedThrough = wakeFrame; // the cap is deliberately forfeited, never banked for a second wake
		result.EnergyDelta = profile.Storage.Where(s => s.Kind is "Battery" or "Jump").Sum(s => s.Amount) - energy;
		foreach (var pair in Totals(profile)) result.ItemDelta[pair.Key] = pair.Value - CollectionExtensions.GetValueOrDefault(before, pair.Key);
		foreach (var pair in before) if (!result.ItemDelta.ContainsKey(pair.Key)) result.ItemDelta[pair.Key] = -pair.Value;
		result.DisabledZones = profile.Upkeep.Where(z => !z.Enabled || !z.Exists || z.ActivationRemainingFrames > Epsilon).Select(z => z.Block).ToArray();
		result.Zones = profile.Upkeep.Select(z => new OfflineZoneResult { Block = z.Block, Exists = z.Exists, Activating = z.ActivationRemainingFrames > Epsilon,
			Exhausted = !z.Enabled, RemainingFrames = z.RemainingFrames, ActivationRemainingFrames = z.ActivationRemainingFrames }).ToList();
		Validate(profile);
		return result;
	}

	private sealed record FeedbackCycle(int Period, bool Steady, bool Cycling, bool[] NextPowered, bool[] NextProducing, bool[] NextTransferring, double[] SettlementOutput, double[] SettlementCharging, double[] PoweredFraction);

	/// <summary>Native BeforeSimulation distributor / deferred working callback / AfterSimulation
	/// demand feedback. Stocks are held only while finding the finite allocation cycle; the ordinary
	/// event loop integrates its actual delivered rates and stops at every stock/timer boundary.</summary>
	private static FeedbackCycle AllocateFeedback(OfflineProfile p, double[] required, double[] maximum,
		double[] input, double[] output, double[] charging, bool single)
	{
		bool[] powered = p.Sinks.Select(s => s.Powered).ToArray();
		bool[] producing = p.Sources.Select(s => s.Producing).ToArray();
		bool[] transferring = p.Storage.Select(s => s.Transferring).ToArray();
		var states = new Dictionary<string, int>();
		var phases = new List<(double[] Input, double[] Output, double[] Charging, bool[] Powered, bool[] Producing, bool[] Transferring)>();
		string Key() => string.Concat(powered.Select(v => v ? '1' : '0')) + ":" + string.Concat(producing.Select(v => v ? '1' : '0')) + ":" + string.Concat(transferring.Select(v => v ? '1' : '0'));
		while (true)
		{
			string key = Key();
			if (states.TryGetValue(key, out int first))
			{
				// Keep transient phases as events. A closed cycle can be integrated in
				// whole periods without inventing a proportional production law.
				if (first != 0 || single)
				{
					var phase = phases[0];
					Array.Copy(phase.Input, input, input.Length); Array.Copy(phase.Output, output, output.Length); Array.Copy(phase.Charging, charging, charging.Length);
					return new(1, false, phases.Count - first > 1, phase.Powered, phase.Producing, phase.Transferring, phase.Output, phase.Charging, phase.Powered.Select(v => v ? 1d : 0).ToArray());
				}
				Array.Clear(input); Array.Clear(output); Array.Clear(charging);
				foreach (var phase in phases)
				{
					for (int i = 0; i < input.Length; i++) input[i] += phase.Input[i] / phases.Count;
					for (int i = 0; i < output.Length; i++) output[i] += phase.Output[i] / phases.Count;
					for (int i = 0; i < charging.Length; i++) charging[i] += phase.Charging[i] / phases.Count;
				}
				return new(phases.Count, phases.Count == 1, phases.Count > 1, powered, producing, transferring, phases[^1].Output, phases[^1].Charging,
					Enumerable.Range(0, input.Length).Select(i => phases.Count(phase => phase.Powered[i]) / (double)phases.Count).ToArray());
			}
			if (phases.Count >= 256) throw new InvalidDataException("Native resource feedback cycle did not repeat");
			states.Add(key, phases.Count);
			var demand = (double[])required.Clone();
			foreach (var (sink, ports) in p.Index.FeedbackPorts)
				demand[sink] = ports.Any(i => producing[i]) ? ports.Max(i => p.Sources[i].OperationalPower) : ports.Max(i => p.Sources[i].IdlePower);
			for (int i = 0; i < p.Storage.Count; i++)
				if (p.Storage[i].PowerSink >= 0 && p.Storage[i].IdlePower >= 0)
					demand[p.Storage[i].PowerSink] = transferring[i] ? p.Storage[i].OperationalPower : p.Storage[i].IdlePower;
			var available = (double[])maximum.Clone();
			for (int i = 0; i < available.Length; i++)
				if (p.Sources[i].PowerSink >= 0 && !powered[p.Sources[i].PowerSink]) available[i] = 0;
			var stores = p.Storage.Select(s => s.Enabled && (s.PowerSink < 0 || powered[s.PowerSink])).ToArray();
			Allocate(p, demand, available, input, output, charging, stores);
			bool[] nextPowered = Enumerable.Range(0, p.Sinks.Count).Select(i => Powered(p, i, demand, input)).ToArray();
			bool[] nextProducing = output.Select(v => v > Epsilon).ToArray();
			bool[] nextTransferring = Enumerable.Range(0, p.Storage.Count).Select(i => charging[i] > Epsilon
				|| p.Index.SourcesOf[i].Any(j => nextProducing[j])
				// ExecuteGasTransfer updates demand only for nonzero transfer. A working
				// callback refreshes it on power change; a quiet frame alone does not.
				|| p.Storage[i].PowerSink >= 0 && transferring[i] && nextPowered[p.Storage[i].PowerSink] == powered[p.Storage[i].PowerSink]).ToArray();
			phases.Add(((double[])input.Clone(), (double[])output.Clone(), (double[])charging.Clone(), nextPowered, nextProducing, nextTransferring));
			powered = nextPowered; producing = nextProducing; transferring = nextTransferring;
		}
	}

	private static double Maximum(OfflineProfile p, OfflineSource source, double sunFrame)
	{
		if (source.Storage >= 0 && p.Storage[source.Storage].Amount <= Epsilon) return 0;
		if (source.Fuel.Any(f => Available(p, f) < 0.000001m)) return 0;
		int bin = source.Curve is { Length: > 0 } ? SunBin(p, source, sunFrame) : 0;
		double curve = source.Curve is { Length: > 0 } ? source.Curve[bin] + ShadowAllowance(source, bin) : 1;
		return source.Maximum * curve;
	}

	private static double ShadowAllowance(OfflineSource source, int bin) => source.ShadowAllowance == null ? 0
		: Math.Min(source.ShadowAllowance[bin], Math.Min(source.Curve[bin] * 0.05, 1 - source.Curve[bin]));

	private static int SunBin(OfflineProfile p, OfflineSource source, double frame) => p.SunPeriodFrames <= 0 ? 0
		: (int)SunPosition(frame, p.SunPeriodFrames, source.Curve.Length) % source.Curve.Length;

	private static double SunPosition(double frame, double period, int count)
	{
		double position = Mod(frame, period) / period * count;
		// Use the same snapped boundary for rate selection and the next event.
		// Native float periods can otherwise leave a remainder below the clock's ULP.
		double boundary = Math.Round(position);
		return Math.Abs(position - boundary) <= Epsilon ? boundary : position;
	}

	/// <summary>Priority groups: non-adaptible blackout leaves supply for lower groups, adaptible
	/// shortage is proportional. Storage pairs charge after ordinary sinks, stockpiles first.</summary>
	internal static void Allocate(OfflineProfile p, double[] demand, double[] maximum, double[] input, double[] output, double[] charging, bool[] workingStorage = null)
	{
		// Engine intake depends on electrical dispatch, which may follow gas in the census.
		// Iterate delivered rates together; resource ordering is never a dependency policy.
		var previous = new double[output.Length];
		for (int pass = 0; pass < 256; pass++)
		{
			AllocatePass(p, demand, maximum, input, output, charging, workingStorage, previous);
			bool stable = true;
			for (int i = 0; i < output.Length; i++)
				if (p.Sources[i].Storage >= 0 && p.Storage[p.Sources[i].Storage].Kind == "Engine"
					&& Math.Abs(output[i] - previous[i]) > Epsilon + Math.Abs(output[i]) * 1e-10) stable = false;
			if (stable) return;
			Array.Copy(output, previous, output.Length);
		}
		throw new InvalidDataException("Coupled engine intake/dispatch did not settle");
	}

	private static void AllocatePass(OfflineProfile p, double[] demand, double[] maximum, double[] input, double[] output, double[] charging, bool[] workingStorage, double[] previous)
	{
		Array.Clear(input); Array.Clear(output); Array.Clear(charging);
		var sourcesOf = p.Index?.SourcesOf ?? ModelIndex.SourcesOfStorage(p);
		// SE-1096: the plan holds what the LINQ groups here were; the sums below run in the same order.
		foreach (var plan in p.Index?.Resources ?? ModelIndex.ResourcePlans(p))
		{
			double available = 0;
			foreach (int i in plan.Sources) available += maximum[i];
			double used = 0;
			var rates = new double[plan.Storage.Length];
			for (int k = 0; k < rates.Length; k++)
			{
				int s = plan.Storage[k];
				rates[k] = workingStorage?[s] == false ? 0 : StorageDemand(p, s, p.Storage[s].Kind == "Engine" ? previous : output, sourcesOf);
			}
			foreach (var group in plan.Ordinary)
			{
				double required = 0;
				bool adaptible = true;
				foreach (var sink in group) { required += sink.Store ? rates[sink.Slot] : demand[sink.Index]; adaptible &= sink.Adaptible; }
				double ratio = p.Simplified ? 1 : required <= available + Epsilon ? 1 : adaptible && required > 0 ? available / required : 0;
				foreach (var sink in group) { if (sink.Store) charging[sink.Index] = rates[sink.Slot] * ratio; else input[sink.Index] = demand[sink.Index] * ratio; }
				double allocated = required * ratio;
				available = Math.Max(0, available - allocated); used += allocated;
			}
			void Dispatch(double needed, bool limitStorage)
			{
				// Native RecomputeResourceDistributionPartial dispatches its paired
				// reservoirs before ordinary source priority groups, even before solar.
				foreach (var group in plan.Dispatch)
				{
					double Capacity(int i) => limitStorage && p.Sources[i].Storage >= 0 && p.Storage[p.Sources[i].Storage].Pair ? output[i] : maximum[i];
					double capacity = 0;
					foreach (int i in group) capacity += Capacity(i);
					double ratio = capacity <= 0 ? 0 : Math.Min(1, needed / capacity);
					foreach (int i in group) output[i] = Capacity(i) * ratio;
					needed = Math.Max(0, needed - capacity * ratio);
				}
			}
			// Stockpiles may deliberately draw from discharging storage.
			double stockRequired = 0;
			foreach (int k in plan.Stockpiles) stockRequired += rates[k];
			double stockRatio = p.Simplified ? 1 : stockRequired <= 0 ? 0 : Math.Min(1, available / stockRequired);
			foreach (int k in plan.Stockpiles) charging[plan.Storage[k]] = rates[k] * stockRatio;
			used += stockRequired * stockRatio;
			Dispatch(used, false);
			// Auto storage can take remaining generator supply, never extra discharge of itself or a peer.
			double external = 0;
			foreach (int i in plan.External) external += maximum[i] - output[i];
			var autoRates = new double[plan.Autos.Length];
			double autoRequired = 0;
			for (int a = 0; a < autoRates.Length; a++)
			{
				int s = plan.Storage[plan.Autos[a]];
				autoRates[a] = workingStorage?[s] == false ? 0 : StorageDemand(p, s, output, sourcesOf);
				autoRequired += autoRates[a];
			}
			double autoRatio = p.Simplified ? 1 : autoRequired <= 0 ? 0 : Math.Min(1, Math.Max(0, external) / autoRequired);
			for (int a = 0; a < autoRates.Length; a++) charging[plan.Storage[plan.Autos[a]]] = autoRates[a] * autoRatio;
			used += autoRequired * autoRatio;
			Dispatch(used, true);
		}
	}

	// MyResourceSinkComponent.SetInputFromDistributor permits positive partial supply for
	// adaptible groups. Factory still needs full supply; zero input cannot bootstrap gas.
	private static bool Powered(OfflineProfile p, int sink, double[] required, double[] input) => sink < 0
		|| (input[sink] > 0 || required[sink] == 0) && (p.Sinks[sink].Adaptible || input[sink] + Epsilon >= required[sink]);

	private static double StorageDemand(OfflineProfile p, int index, double[] output, int[][] sourcesOf)
	{
		var store = p.Storage[index];
		double outgoing = sourcesOf[index].Sum(i => output[i] * p.Sources[i].StorageCost);
		if (!store.Enabled || store.Kind == "Battery" && (store.Mode == 2 || store.Full)) return 0;
		double gap = Math.Max(0, store.Capacity - store.Amount);
		if (store.Kind == "Battery") return Math.Min(store.MaxInput, gap * 2160 + outgoing * 216000);
		if (store.Kind == "Engine") return (Math.Min(gap, store.Capacity / 20) + outgoing) * 60;
		if (store.Kind == "Tank") return Math.Min(store.MaxInput, gap * 60 + outgoing * 60);
		return gap > Epsilon ? store.MaxInput : 0;
	}

	private static OfflineRecipe Select(OfflineProfile p, OfflineProduction production)
	{
		if (!production.Enabled) return null;
		if (production.Refinery)
		{
			// Recipes are ordered at capture by local input stacks, then network reachability order.
			return production.Recipes.FirstOrDefault(r => CanMake(p, r, 0.000001m));
		}
		foreach (var queued in production.Queue.Where(q => q.Amount >= 1))
		{
			var recipe = production.Recipes.FirstOrDefault(r => r.Id == queued.Recipe);
			if (recipe != null && CanMake(p, recipe, 1)) return recipe;
		}
		return null;
	}

	private static bool CanMake(OfflineProfile p, OfflineRecipe recipe, decimal units) => recipe.UnitsPerFrame > 0
		&& (p.Index?.CanMake(p, recipe, units) ?? RecipeTransaction(p, recipe, units, false));

	internal static bool RecipeTransaction(OfflineProfile p, OfflineRecipe recipe, decimal units, bool apply, Dictionary<(int, string), decimal> applied = null)
	{
		var stock = new Dictionary<(int Inventory, string Item), decimal>();
		var deltas = new Dictionary<(int Inventory, string Item), decimal>();
		// SE-1096: an inventory's free room only when an output leg first reads it. Computed for every inventory on
		// every call (107 cargos on a base), it was most of a long wake's model time: infeasible recipes are checked
		// again each event, and their input legs return before any output leg. Inputs come first, so an inventory's
		// earlier input changes wait in order and are replayed onto the same expressions: the same values.
		// SE-3421: a dictionary, since most checks touch a few of the inventories; arrays for all of them were most of a step.
		var free = new Dictionary<int, (decimal Volume, decimal Mass)>();
		Dictionary<int, List<(decimal Volume, decimal Mass)>> waiting = null;
		void Room(int i)
		{
			if (free.ContainsKey(i)) return;
			decimal volume = Math.Max(0, p.Inventories[i].MaxVolume - Volume(p, i)), mass = Math.Max(0, p.Inventories[i].MaxMass - Mass(p, i));
			if (waiting != null && waiting.Remove(i, out var changes))
				foreach (var change in changes) { volume -= change.Volume; mass -= change.Mass; }
			free[i] = (volume, mass);
		}
		foreach (var leg in recipe.Inputs.Select(m => (Material: m, Sign: -1)).Concat(recipe.Outputs.Select(m => (Material: m, Sign: 1))))
		{
			var material = leg.Material; var item = p.Items[material.Item];
			decimal left = material.Amount * units;
			foreach (int i in leg.Sign < 0 && p.Index != null ? p.Index.Holders(p, material) : material.Inventories)
			{
				var key = (i, material.Item);
				if (!stock.TryGetValue(key, out decimal held)) held = Amount(p.Inventories[i], material.Item);
				if (leg.Sign > 0) Room(i);
				decimal fits = leg.Sign < 0 ? held : Math.Min(item.Volume > 0 ? free[i].Volume / item.Volume : decimal.MaxValue / 4,
					item.Mass > 0 ? free[i].Mass / item.Mass : decimal.MaxValue / 4);
				decimal amount = Math.Min(left, fits), delta = amount * leg.Sign;
				if (delta == 0) continue; // SE-3421: most cargos hold nothing of an item
				stock[key] = held + delta; deltas[key] = CollectionExtensions.GetValueOrDefault(deltas, key) + delta;
				if (free.TryGetValue(i, out var room)) free[i] = (room.Volume - delta * item.Volume, room.Mass - delta * item.Mass);
				else
				{
					waiting ??= new();
					if (!waiting.TryGetValue(i, out var changes)) waiting[i] = changes = new();
					changes.Add((delta * item.Volume, delta * item.Mass));
				}
				left -= amount;
				if (left <= 0) break;
			}
			if (left > 0) return false;
		}
		if (apply)
			foreach (var delta in deltas)
			{
				Add(p.Inventories[delta.Key.Inventory], delta.Key.Item, delta.Value);
				if (applied != null) Accumulate(applied, delta.Key, delta.Value);
			}
		return true;
	}

	// While Simulate runs, the stock sums are memos of these same expressions; Add drops an inventory's memo.
	internal static decimal Amount(OfflineInventory inventory, string item)
	{
		var memo = inventory.Memo;
		if (memo == null) return inventory.Stacks.Where(s => s.Item == item).Sum(s => s.Amount);
		if (!memo.Amounts.TryGetValue(item, out decimal amount)) memo.Amounts[item] = amount = inventory.Stacks.Where(s => s.Item == item).Sum(s => s.Amount);
		return amount;
	}
	private static decimal Available(OfflineProfile p, OfflineMaterial material) => p.Index?.Available(p, material) ?? material.Inventories.Sum(i => Amount(p.Inventories[i], material.Item));
	private static decimal Volume(OfflineProfile p, int i)
	{
		var memo = p.Inventories[i].Memo;
		return memo == null ? p.Inventories[i].Stacks.Sum(s => s.Amount * p.Items[s.Item].Volume) : memo.Volume ??= p.Inventories[i].Stacks.Sum(s => s.Amount * p.Items[s.Item].Volume);
	}
	private static decimal Mass(OfflineProfile p, int i)
	{
		var memo = p.Inventories[i].Memo;
		return memo == null ? p.Inventories[i].Stacks.Sum(s => s.Amount * p.Items[s.Item].Mass) : memo.Mass ??= p.Inventories[i].Stacks.Sum(s => s.Amount * p.Items[s.Item].Mass);
	}
	private static decimal Fits(OfflineProfile p, OfflineMaterial m) => m.Inventories.Sum(i => Free(p, i, m.Item));
	private static decimal Free(OfflineProfile p, int i, string item)
	{
		var spec = p.Items[item]; var inventory = p.Inventories[i];
		decimal volume = spec.Volume > 0 ? Math.Max(0, inventory.MaxVolume - Volume(p, i)) / spec.Volume : decimal.MaxValue / 4;
		decimal mass = spec.Mass > 0 ? Math.Max(0, inventory.MaxMass - Mass(p, i)) / spec.Mass : decimal.MaxValue / 4;
		return Math.Min(volume, mass);
	}

	private static void Change(OfflineProfile p, Dictionary<(int, string), decimal> changes, OfflineMaterial material, decimal rate)
	{
		if (rate == 0) return;
		bool Accepts(int i)
		{
			if (rate < 0) return Amount(p.Inventories[i], material.Item) > 0;
			if (Free(p, i, material.Item) >= 0.000001m) return true;
			// A conveyor pull can free the same full cargo that receives production this segment.
			var spec = p.Items[material.Item];
			decimal volumeRate = rate * spec.Volume, massRate = rate * spec.Mass;
			foreach (var change in changes.Where(c => c.Key.Item1 == i))
			{ volumeRate += change.Value * p.Items[change.Key.Item2].Volume; massRate += change.Value * p.Items[change.Key.Item2].Mass; }
			return (Volume(p, i) < p.Inventories[i].MaxVolume || volumeRate <= 0)
				&& (Mass(p, i) < p.Inventories[i].MaxMass || massRate <= 0);
		}
		int chosen = (rate < 0 && p.Index != null ? p.Index.Holders(p, material) : material.Inventories).FirstOrDefault(Accepts, -1);
		if (chosen < 0) throw new InvalidDataException("Resource flow has no inventory destination");
		changes[(chosen, material.Item)] = CollectionExtensions.GetValueOrDefault(changes, (chosen, material.Item)) + rate;
	}

	private static void Transfer(OfflineProfile p, OfflineMaterial material, decimal amount, Dictionary<(int, string), decimal> applied = null)
	{
		foreach (int i in material.Inventories)
		{
			decimal delta = amount < 0 ? -Math.Min(-amount, Amount(p.Inventories[i], material.Item)) : Math.Min(amount, Free(p, i, material.Item));
			Add(p.Inventories[i], material.Item, delta);
			if (applied != null && delta != 0) Accumulate(applied, (i, material.Item), delta);
			amount -= delta;
			if (amount == 0) return;
		}
		if (Math.Abs(amount) > 0.000001m) throw new InvalidDataException("Inventory transaction exceeds its stock or capacity");
	}

	private static void Add(OfflineInventory inventory, string item, decimal amount)
	{
		if (amount > 0)
		{
			var stack = inventory.Stacks.FirstOrDefault(s => s.Item == item);
			inventory.Memo?.Changed(item, stack == null);
			if (stack == null) inventory.Stacks.Add(new() { Item = item, Amount = amount }); else stack.Amount += amount;
			return;
		}
		inventory.Memo?.Changed(item, false);
		foreach (var stack in inventory.Stacks.Where(s => s.Item == item))
		{
			decimal removed = Math.Min(stack.Amount, -amount);
			stack.Amount -= removed; amount += removed;
			if (amount >= 0) break;
		}
		if (amount < -0.000001m) throw new InvalidDataException("Offline stock underflow");
	}

	private static bool UpdateZones(OfflineProfile p, double[] required, double[] input, OfflineResult result, Dictionary<(int, string), decimal> applied)
	{
		bool changed = false;
		foreach (var zone in p.Upkeep.Where(z => z.Enabled))
		{
			bool powered = Powered(p, zone.PowerSink, required, input);
			if (!powered && zone.Exists) { zone.Exists = false; zone.ActivationRemainingFrames = 0; changed = true; }
			else if (powered && !zone.Exists && zone.RemainingFrames > Epsilon)
			{
				zone.Exists = true; zone.ActivationRemainingFrames = Math.Max(100, zone.ActivationFrames); changed = true;
			}
			else if (powered && zone.Exists && zone.ActivationRemainingFrames <= Epsilon && zone.RemainingFrames <= Epsilon)
			{
				if (Available(p, zone.Chips) >= zone.Chips.Amount)
				{
					Transfer(p, zone.Chips, -zone.Chips.Amount, applied); zone.RemainingFrames = zone.PeriodFrames;
					result.UpkeepConsumed[zone.Block] = CollectionExtensions.GetValueOrDefault(result.UpkeepConsumed, zone.Block) + zone.Chips.Amount;
				}
				else { zone.Enabled = false; zone.Exists = false; zone.RemainingFrames = 0; }
				changed = true;
			}
		}
		return changed;
	}

	// One lookup where `sums[key] = GetValueOrDefault(sums, key) + value` took two; a new key also stores 0 + value.
	private static void Accumulate<TKey>(Dictionary<TKey, double> sums, TKey key, double value) => CollectionsMarshal.GetValueRefOrAddDefault(sums, key, out _) += value;
	private static void Accumulate<TKey>(Dictionary<TKey, decimal> sums, TKey key, decimal value) => CollectionsMarshal.GetValueRefOrAddDefault(sums, key, out _) += value;

	private static Dictionary<string, decimal> Totals(OfflineProfile p) => p.Inventories.SelectMany(i => i.Stacks).GroupBy(s => s.Item).ToDictionary(g => g.Key, g => g.Sum(s => s.Amount));
	private static double Mod(double value, double period) => (value % period + period) % period;

	internal static void ValidateClock(OfflineProfile p)
	{
		if (p.Schema is not (1 or OfflineProfile.CurrentSchema or OfflineProfile.ClusterSchema) || p.SimulatedThrough < p.FrozenFrame || p.FrozenFrame < 0
			|| (p.Schema == 1 ? p.ClockFrameSeconds is not (.016 or (1.0 / 60)) || p.SimulatedThrough != p.FrozenFrame : p.ClockFrameSeconds != 1.0 / 60)
			|| (p.Schema == OfflineProfile.ClusterSchema
				? !Guid.TryParseExact(p.ClockEpoch, "D", out _) || p.ClockDomain is not ("ClusterLocal" or "ClusterAuthority")
					|| !p.SunClockTicks.HasValue || p.SunClockTicks < 0
					|| (p.ClockDomain == "ClusterAuthority" ? p.ClockGeneration <= 0 : p.ClockGeneration != 0)
				: p.ClockDomain != null || p.ClockEpoch != null || p.ClockGeneration != 0)
			|| !double.IsFinite(p.ResourceFrameRemaining) || p.ResourceFrameRemaining <= 0 || p.ResourceFrameRemaining > 1
			|| !double.IsFinite(p.SunFrame) || !double.IsFinite(p.SunPeriodFrames) || p.SunPeriodFrames < 0) throw new InvalidDataException("Invalid offline profile clock/schema");
	}

	internal static void Validate(OfflineProfile p)
	{
		ValidateClock(p);
		foreach (var item in p.Items.Values) if (item.Volume < 0 || item.Mass < 0) throw new InvalidDataException("Invalid item dimensions");
		for (int i = 0; i < p.Inventories.Count; i++)
		{
			var inventory = p.Inventories[i];
			if (inventory.Stacks.Any(s => s.Amount < 0 || !p.Items.ContainsKey(s.Item))) throw new InvalidDataException("Invalid offline inventory stock");
			// Existing overfilled inventories are allowed at capture; the model must never add to them.
			if (inventory.MaxVolume < 0 || inventory.MaxMass < 0) throw new InvalidDataException("Invalid offline inventory limits");
		}
		foreach (var s in p.Storage)
			if (!double.IsFinite(s.Amount) || !double.IsFinite(s.Capacity) || s.Amount < -Epsilon
				|| s.Amount > s.Capacity + Epsilon && (s.Kind != "Engine" || s.Amount - s.Capacity > s.MaxInput * s.InputConversion + Epsilon)
				|| s.PowerSink < -1 || s.PowerSink >= p.Sinks.Count
				|| !double.IsFinite(s.IdlePower) || s.IdlePower < 0 && s.IdlePower != -1 || !double.IsFinite(s.OperationalPower) || s.OperationalPower < 0
				|| !double.IsFinite(s.TickFrames) || s.TickFrames < 0 || s.TickFrames > 100
				|| !double.IsFinite(s.ElapsedFrames) || s.ElapsedFrames < 0 || s.ElapsedFrames > 100
				|| !double.IsFinite(s.AccountedEnergy) || Math.Abs(s.AccountedEnergy) > s.Capacity + Epsilon
				|| s.Sampling && s.TickFrames <= 0
				|| s.TickFrames > 0 && s.Kind != "Battery"
				|| s.Creative && (s.Kind != "Battery" || s.Resource != Electricity || s.TickFrames != 100 || s.Mode is < 0 or > 2
					|| !double.IsFinite(s.RechargeEfficiency) || s.RechargeEfficiency < 0)
				|| s.Capacity < 0 || !double.IsFinite(s.MaxInput) || s.MaxInput < 0 || !double.IsFinite(s.InputConversion) || s.InputConversion < 0)
				throw new InvalidDataException($"Invalid offline reservoir {s.Block} ({s.Kind}): amount={s.Amount:R}, capacity={s.Capacity:R}");
		foreach (var source in p.Sources)
			if (!double.IsFinite(source.Maximum) || source.Maximum < 0 || source.Storage < -1 || source.Storage >= p.Storage.Count
				|| !double.IsFinite(source.FuelTickFrames) || source.FuelTickFrames < 0 || source.FuelTickFrames > 21600000
				|| !double.IsFinite(source.FuelElapsedFrames) || source.FuelElapsedFrames < 0 || source.FuelElapsedFrames > 21600000
				|| !double.IsFinite(source.FuelTier2AfterFrames) || source.FuelTier2AfterFrames < -1
				|| !double.IsFinite(source.FuelTier2TickFrames) || source.FuelTier2TickFrames < 0
				|| source.FuelTier2AfterFrames >= 0 && source.FuelTier2TickFrames <= 0
				|| source.PowerFeedback && (source.PowerSink < 0 || source.IdlePower < 0)
				|| source.PowerSink < -1 || source.PowerSink >= p.Sinks.Count || !double.IsFinite(source.StorageCost) || source.StorageCost < 0
				|| !double.IsFinite(source.IdlePower) || source.IdlePower < 0 && source.IdlePower != -1 || !double.IsFinite(source.OperationalPower) || source.OperationalPower < 0
				|| source.Curve?.Any(v => !double.IsFinite(v) || v < 0 || v > 1) == true) throw new InvalidDataException("Invalid offline source");
		foreach (var source in p.Sources.Where(s => s.ShadowAllowance != null))
			if (source.Kind != "Environmental" || source.Resource != Electricity || source.Storage >= 0 || source.Fuel.Count != 0
				|| source.Curve == null || source.ShadowAllowance.Length != source.Curve.Length
				|| source.ShadowAllowance.Where((extra, i) => !double.IsFinite(extra) || extra < 0
					|| extra > source.Curve[i] * 0.05 * (1 + ShadowRounding) || source.Curve[i] + extra > 1 + ShadowRounding).Any())
				throw new InvalidDataException("Invalid solar shadow allowance");
		foreach (var sink in p.Sinks) if (!double.IsFinite(sink.Required) || sink.Required < 0) throw new InvalidDataException("Invalid offline sink");
		foreach (var material in p.Sources.SelectMany(s => s.Fuel).Concat(p.Production.SelectMany(b => b.Recipes).SelectMany(r => r.Inputs.Concat(r.Outputs)))
			.Concat(p.Upkeep.Select(z => z.Chips)))
			if (material == null || material.Amount <= 0 || !p.Items.ContainsKey(material.Item)
				|| material.Inventories.Any(i => i < 0 || i >= p.Inventories.Count) || material.Inventories.Distinct().Count() != material.Inventories.Length)
				throw new InvalidDataException("Invalid offline material path");
		foreach (var production in p.Production)
		{
			if (production.PowerSink < -1 || production.PowerSink >= p.Sinks.Count || !double.IsFinite(production.Progress) || production.Progress < 0 || production.Progress > 1)
				throw new InvalidDataException("Invalid production state");
			foreach (var recipe in production.Recipes) if (!double.IsFinite(recipe.UnitsPerFrame) || recipe.UnitsPerFrame <= 0) throw new InvalidDataException("Invalid production throughput");
			if (production.Queue.Any(q => q.Amount < 0)) throw new InvalidDataException("Invalid production queue");
		}
		foreach (var zone in p.Upkeep)
			if (!double.IsFinite(zone.PeriodFrames) || zone.PeriodFrames <= 0 || !double.IsFinite(zone.RemainingFrames) || zone.RemainingFrames < 0
				|| zone.PowerSink < -1 || zone.PowerSink >= p.Sinks.Count || !double.IsFinite(zone.ActivationFrames) || zone.ActivationFrames < 0
				|| !double.IsFinite(zone.ActivationRemainingFrames) || zone.ActivationRemainingFrames < 0 || !double.IsFinite(zone.OperationalPower) || zone.OperationalPower < 0
				|| !double.IsFinite(zone.IdlePower) || zone.IdlePower < 0) throw new InvalidDataException("Invalid upkeep state");
	}
}
