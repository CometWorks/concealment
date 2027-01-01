// Copyright (c) 2026 CometWorks. Extracted from Cluster (MIT origin).
// See ServerPlugin/Accounting/LICENSE and NOTICE for the retained permission notice.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Concealment.Accounting;

/// <summary>SE-1096: what one OfflineModel.Simulate call looks up again and again, built once. The stock sums and recipe checks
/// are memos of the same expressions over the same stacks, dropped by every stock change, so every value and its
/// decimal scale are the ones a fresh evaluation gives. The allocation plan is the LINQ grouping and ordering of
/// AllocatePass over the profile's fixed fields (resource, priority, group, pair, mode).</summary>
internal sealed class ModelIndex
{
	private long version;
	private readonly long[] changed;
	private readonly Dictionary<(OfflineRecipe, decimal), Check> feasible = new();
	private readonly Dictionary<(string, decimal), List<Check>> checks = new();
	// SE-3421: blocks on one conveyor network name the same item in the same inventories, so they share its sum. It is
	// kept until that item changes, not until anything in one of up to hundreds of cargos does.
	private readonly Dictionary<OfflineMaterial, StockSum> available = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<string, List<StockSum>> sums = new();
	private readonly Dictionary<string, long> itemChanged = new(), itemStacked = new();
	internal readonly int[][] SourcesOf;
	internal readonly (int Sink, int[] Sources)[] FeedbackPorts;
	internal readonly ResourcePlan[] Resources;
	internal readonly bool[] ElectricSource, ElectricSink, ElectricStorage;
	internal readonly Dictionary<int, (long From, long Until)> SunBinChanges = new();

	internal ModelIndex(OfflineProfile p)
	{
		changed = new long[p.Inventories.Count];
		for (int i = 0; i < p.Inventories.Count; i++) p.Inventories[i].Memo = new(this, i);
		SourcesOf = SourcesOfStorage(p);
		FeedbackPorts = p.Sources.Select((s, i) => (Source: s, Index: i)).Where(s => s.Source.PowerFeedback).GroupBy(s => s.Source.PowerSink)
			.Select(g => (g.Key, g.Select(s => s.Index).ToArray())).ToArray();
		Resources = ResourcePlans(p);
		ElectricSource = p.Sources.Select(s => s.Resource == OfflineModel.Electricity).ToArray();
		ElectricSink = p.Sinks.Select(s => s.Resource == OfflineModel.Electricity).ToArray();
		ElectricStorage = p.Storage.Select(s => s.Resource == OfflineModel.Electricity).ToArray();
	}

	// Allocate is also called on a bare profile, outside Simulate.
	internal static int[][] SourcesOfStorage(OfflineProfile p) =>
		Enumerable.Range(0, p.Storage.Count).Select(s => Enumerable.Range(0, p.Sources.Count).Where(i => p.Sources[i].Storage == s).ToArray()).ToArray();
	internal static ResourcePlan[] ResourcePlans(OfflineProfile p) =>
		p.Sinks.Select(s => s.Resource).Concat(p.Sources.Select(s => s.Resource)).Concat(p.Storage.Select(s => s.Resource)).Distinct()
			.Select(resource => new ResourcePlan(p, resource)).ToArray();

	internal void Changed(int inventory, string item, bool newStack)
	{
		changed[inventory] = itemChanged[item] = ++version;
		if (newStack) itemStacked[item] = version;
	}

	// A recipe check reads only the stock and free room of the inventories its legs name. Refineries on one conveyor
	// network have equal recipes and share the answer.
	internal bool CanMake(OfflineProfile p, OfflineRecipe recipe, decimal units)
	{
		if (!feasible.TryGetValue((recipe, units), out var check)) feasible[(recipe, units)] = check = Shared(recipe, units);
		if (check.At == version) return check.Value;
		if (check.At < 0 || !Fresh(check.Used, check.At))
		{
			check.Value = true;
			// SE-3421: most recipes of a large base wait for ingredients. The transaction fails on the same sum.
			foreach (var input in recipe.Inputs) if (Available(p, input) < input.Amount * units) { check.Value = false; break; }
			if (check.Value) check.Value = OfflineModel.RecipeTransaction(p, recipe, units, false);
		}
		check.At = version;
		return check.Value;
	}

	private Check Shared(OfflineRecipe recipe, decimal units)
	{
		string key = string.Join(";", recipe.Inputs.Append(null).Concat(recipe.Outputs).Select(m => m == null ? "" : FormattableString.Invariant($"{m.Item} {m.Amount}")));
		if (!checks.TryGetValue((key, units), out var known)) checks[(key, units)] = known = [];
		var check = known.Find(c => c.Recipe.Inputs.Concat(c.Recipe.Outputs).Zip(recipe.Inputs.Concat(recipe.Outputs)).All(m => m.First.Inventories.AsSpan().SequenceEqual(m.Second.Inventories)));
		if (check == null)
			known.Add(check = new() { Recipe = recipe, Used = recipe.Inputs.Concat(recipe.Outputs).SelectMany(m => m.Inventories).Distinct().ToArray() });
		return check;
	}

	private sealed class Check
	{
		internal OfflineRecipe Recipe;
		internal int[] Used;
		internal long At = -1;
		internal bool Value;
	}

	internal decimal Available(OfflineProfile p, OfflineMaterial material)
	{
		var sum = Stock(p, material);
		if (sum.At < 0 || itemChanged.TryGetValue(material.Item, out long at) && at > sum.At)
		{
			decimal value = 0;
			foreach (int i in sum.Holders) value += OfflineModel.Amount(p.Inventories[i], material.Item);
			sum.Value = value;
			sum.At = version;
		}
		return sum.Value;
	}

	/// <summary>The material's inventories that have a stack of it, in their order. The others hold none.</summary>
	internal int[] Holders(OfflineProfile p, OfflineMaterial material) => Stock(p, material).Holders;

	private StockSum Stock(OfflineProfile p, OfflineMaterial material)
	{
		if (!available.TryGetValue(material, out var sum))
		{
			if (!sums.TryGetValue(material.Item, out var known)) sums[material.Item] = known = [];
			sum = known.Find(s => s.Inventories.AsSpan().SequenceEqual(material.Inventories));
			if (sum == null) known.Add(sum = new() { Inventories = material.Inventories });
			available[material] = sum;
		}
		// Add never takes an empty stack away, so only a new one changes the holders.
		if (sum.Holders == null || itemStacked.TryGetValue(material.Item, out long at) && at > sum.HoldersAt)
		{
			sum.Holders = material.Inventories.Where(i => p.Inventories[i].Stacks.Any(s => s.Item == material.Item)).ToArray();
			sum.HoldersAt = version;
		}
		return sum;
	}

	private sealed class StockSum
	{
		internal int[] Inventories, Holders;
		internal long At = -1, HoldersAt;
		internal decimal Value;
	}

	private bool Fresh(int[] inventories, long at)
	{
		foreach (int i in inventories) if (changed[i] > at) return false;
		return true;
	}

	internal static void Release(OfflineProfile p)
	{
		p.Index = null;
		foreach (var inventory in p.Inventories) inventory.Memo = null;
	}
}

internal sealed class InventoryMemo(ModelIndex index, int inventory)
{
	internal decimal? Volume, Mass;
	internal readonly Dictionary<string, decimal> Amounts = new();

	internal void Changed(string item, bool newStack)
	{
		Volume = Mass = null;
		Amounts.Remove(item);
		index.Changed(inventory, item, newStack);
	}
}

/// <summary>AllocatePass for one resource. Groups keep LINQ's order: GroupBy by first appearance, then a stable
/// OrderBy priority. Sinks come before non-paired storage in the ordinary groups, as they were concatenated.</summary>
internal sealed class ResourcePlan
{
	internal readonly int[] Sources, Storage, Stockpiles, Autos, External;
	internal readonly (int Index, bool Store, bool Adaptible, int Slot)[][] Ordinary;
	internal readonly int[][] Dispatch;

	internal ResourcePlan(OfflineProfile p, string resource)
	{
		Sources = Enumerable.Range(0, p.Sources.Count).Where(i => p.Sources[i].Resource == resource).ToArray();
		Storage = Enumerable.Range(0, p.Storage.Count).Where(i => p.Storage[i].Resource == resource).ToArray();
		var ordinary = Enumerable.Range(0, p.Sinks.Count).Where(i => p.Sinks[i].Resource == resource)
			.Select(i => (Key: (p.Sinks[i].Priority, p.Sinks[i].Group), Entry: (Index: i, Store: false, p.Sinks[i].Adaptible, Slot: -1)))
			.Concat(Storage.Select((s, slot) => (Index: s, Slot: slot)).Where(s => !p.Storage[s.Index].Pair)
				.Select(s => (Key: (p.Storage[s.Index].Priority, p.Storage[s.Index].Group), Entry: (s.Index, Store: true, Adaptible: true, s.Slot))))
			.ToList();
		Ordinary = ordinary.GroupBy(s => s.Key).OrderBy(g => g.Key.Priority).Select(g => g.Select(s => s.Entry).ToArray()).ToArray();
		Dispatch = Sources.GroupBy(i => p.Sources[i].Storage >= 0 && p.Storage[p.Sources[i].Storage].Pair
			? (Priority: int.MinValue, Group: "") : (p.Sources[i].Priority, p.Sources[i].Group)).OrderBy(g => g.Key.Priority).Select(g => g.ToArray()).ToArray();
		Stockpiles = Enumerable.Range(0, Storage.Length).Where(k => p.Storage[Storage[k]].Pair && p.Storage[Storage[k]].Mode == 1).ToArray();
		Autos = Enumerable.Range(0, Storage.Length).Where(k => p.Storage[Storage[k]].Pair && p.Storage[Storage[k]].Mode != 1).ToArray();
		External = Sources.Where(i => p.Sources[i].Storage < 0 || !p.Storage[p.Sources[i].Storage].Pair).ToArray();
	}
}
