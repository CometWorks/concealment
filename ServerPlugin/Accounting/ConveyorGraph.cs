using System;
using System.Collections.Generic;
using System.Linq;

namespace Concealment.Accounting;

/// <summary>SE-3435: the conveyor lines of a base, read once. The recording asks for connections between very many pairs of
/// blocks, and the game's own search for each pair froze a server on a very large base. Lines can be one-way.</summary>
/// <param name="lines">The blocks that one conveyor line leads to from a block, and whether the line takes large items.</param>
/// <param name="inTime">Called once per visited block; throws to give up.</param>
internal sealed class ConveyorGraph<T> where T : class
{
	private readonly Dictionary<T, List<(T Block, bool Large)>> to = new(), from = new();
	private readonly Action inTime;

	internal ConveyorGraph(IEnumerable<T> blocks, Func<T, IEnumerable<(T Block, bool Large)>> lines, Action inTime)
	{
		this.inTime = inTime;
		var queue = new Queue<T>();
		void Add(T block) { if (from.TryAdd(block, [])) queue.Enqueue(block); }
		foreach (var block in blocks) Add(block);
		while (queue.TryDequeue(out var block))
		{
			inTime();
			to[block] = lines(block).ToList();
			foreach (var (other, large) in to[block]) { Add(other); from[other].Add((block, large)); }
		}
	}

	internal IEnumerable<T> Blocks => from.Keys;

	/// <summary>For each block the lowest id among the blocks that it reaches, itself included. Goes backwards from the lowest
	/// id up: whatever reaches a block and has no id yet gets that block's id, so every line is followed once.</summary>
	internal Dictionary<T, long> Lowest(IEnumerable<(T Block, long Id)> blocks)
	{
		var lowest = new Dictionary<T, long>();
		var queue = new Queue<T>();
		foreach (var (block, id) in blocks.OrderBy(b => b.Id))
		{
			if (lowest.TryAdd(block, id)) queue.Enqueue(block);
			while (queue.TryDequeue(out var reached))
			{
				inTime();
				foreach (var (other, _) in from[reached]) if (lowest.TryAdd(other, id)) queue.Enqueue(other);
			}
		}
		return lowest;
	}

	/// <summary>The blocks that an item gets to from <paramref name="sender"/>, which itself needs no access.</summary>
	internal HashSet<T> Receivers(T sender, bool large, Func<T, bool> passes)
	{
		var found = new HashSet<T> { sender };
		var queue = new Queue<T>(found);
		while (queue.TryDequeue(out var block))
		{
			inTime();
			foreach (var (other, wide) in to[block])
				if ((wide || !large) && !found.Contains(other) && passes(other)) { found.Add(other); queue.Enqueue(other); }
		}
		return found;
	}

	/// <summary>The blocks from which an item gets to <paramref name="receiver"/>: the other direction of <see cref="Receivers"/>.</summary>
	internal HashSet<T> Senders(T receiver, bool large, Func<T, bool> passes)
	{
		var found = new HashSet<T> { receiver };
		if (!passes(receiver)) return found;
		var queue = new Queue<T>(found);
		while (queue.TryDequeue(out var block))
		{
			inTime();
			foreach (var (other, wide) in from[block])
				if ((wide || !large) && found.Add(other) && passes(other)) queue.Enqueue(other);
		}
		return found;
	}
}
