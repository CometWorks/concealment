using System;

namespace Concealment.Accounting;

/// <summary>SE-3435: how long recordings may hold the game thread in one frame, for all units that go offline in it together.
/// Times in seconds.</summary>
internal sealed class RecordingTime
{
	/// <summary>What a unit gets even when others used up the limit: enough for an ordinary base that goes offline in
	/// the same frame as a very large one.</summary>
	internal const double Least = 0.1;
	private long frame = -1;
	private double spent;

	internal double Left(long now, double limit)
	{
		if (frame != now) { frame = now; spent = 0; }
		return Math.Max(limit - spent, Math.Min(limit, Least));
	}
	/// <summary>Others left most of the limit: a recording that is cut off now would be in a frame of its own, too.</summary>
	internal bool MostLeft(double limit) => spent < limit / 2;
	internal void Spend(double seconds) => spent += seconds;
}
