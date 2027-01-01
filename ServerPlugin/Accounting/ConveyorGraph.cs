using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Concealment.Accounting;

/// <summary>SE-3435: the conveyor lines of a base, read once. The recording asks for connections between very many pairs of
/// blocks, and the game's own search for each pair froze a server on a very large base. Lines can be one-way.</summary>
/// <param name="lines">The blocks that one conveyor line leads to from a block, and whether the line takes large items.</param>
/// <param name="inTime">Called once per visited block; throws to give up.</param>
internal sealed class ConveyorGraph<T> where T : class
{
	private readonly Dictionary<T, int> numbers = new();
	private readonly List<T> blocks = [];
	private readonly List<(int Block, bool Large)[]> to = [];
	private readonly List<List<(int Block, bool Large)>> from = [];
	private readonly Action inTime;

	internal ConveyorGraph(IEnumerable<T> start, Func<T, IEnumerable<(T Block, bool Large)>> lines, Action inTime)
	{
		this.inTime = inTime;
		int Number(T block)
		{
			if (numbers.TryGetValue(block, out int number)) return number;
			numbers[block] = number = blocks.Count;
			blocks.Add(block); from.Add([]);
			return number;
		}
		foreach (var block in start) Number(block);
		for (int i = 0; i < blocks.Count; i++) // grows with the blocks that the lines lead to
		{
			inTime();
			to.Add(lines(blocks[i]).Select(l => (Number(l.Block), l.Large)).ToArray());
			foreach (var (other, large) in to[i]) from[other].Add((i, large));
		}
	}

	internal IReadOnlyList<T> Blocks => blocks;
	internal int Number(T block) => numbers[block];

	/// <summary>Whether a search found this block. The game's own lists can still name a block that was just removed.</summary>
	internal bool Found(BitArray found, T block) => numbers.TryGetValue(block, out int number) && found[number];

	/// <summary>For each block the lowest id among the blocks that it reaches, itself included, by <see cref="Number"/>. Goes
	/// backwards from the lowest id up: whatever reaches a block and has no id yet gets that block's id, so every line is
	/// followed once.</summary>
	internal long[] Lowest(IEnumerable<(T Block, long Id)> ids)
	{
		var lowest = new long[blocks.Count];
		var known = new BitArray(blocks.Count);
		var queue = new Queue<int>();
		void Add(int block, long id) { if (known[block]) return; known[block] = true; lowest[block] = id; queue.Enqueue(block); }
		foreach (var (block, id) in ids.OrderBy(b => b.Id))
		{
			Add(numbers[block], id);
			while (queue.TryDequeue(out int reached))
			{
				inTime();
				foreach (var (other, _) in from[reached]) Add(other, id);
			}
		}
		return lowest;
	}

	/// <summary>The blocks that an item gets to from <paramref name="sender"/>, which itself needs no access. One bit per block
	/// by <see cref="Number"/>, as a recording keeps hundreds of these.</summary>
	internal BitArray Receivers(T sender, bool large, Func<T, bool> passes)
	{
		var found = new BitArray(blocks.Count) { [numbers[sender]] = true };
		var queue = new Queue<int>([numbers[sender]]);
		while (queue.TryDequeue(out int block))
		{
			inTime();
			foreach (var (other, wide) in to[block])
				if ((wide || !large) && !found[other] && passes(blocks[other])) { found[other] = true; queue.Enqueue(other); }
		}
		return found;
	}

	/// <summary>The blocks from which an item gets to <paramref name="receiver"/>: the other direction of <see cref="Receivers"/>.</summary>
	internal BitArray Senders(T receiver, bool large, Func<T, bool> passes)
	{
		var found = new BitArray(blocks.Count) { [numbers[receiver]] = true };
		if (!passes(receiver)) return found;
		var queue = new Queue<int>([numbers[receiver]]);
		while (queue.TryDequeue(out int block))
		{
			inTime();
			foreach (var (other, wide) in from[block])
				if ((wide || !large) && !found[other]) { found[other] = true; if (passes(blocks[other])) queue.Enqueue(other); }
		}
		return found;
	}
}
