using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.GameSystems.Conveyors;
using VRage.Game;

namespace Concealment.Accounting;

/// <summary>SE-3435: what the game's conveyor searches answer about the blocks of one recording, from one look at the lines.
/// Game thread, valid within one frame.</summary>
internal sealed class ConveyorAccess(MyCubeBlock[] blocks, Action inTime)
{
	private ConveyorGraph<IMyConveyorEndpoint> graph;
	private Dictionary<IMyConveyorEndpoint, long> circuits;
	private MyConveyorSorter[] sorters;
	private readonly Dictionary<MyDefinitionId, string> ways = new();
	private readonly Dictionary<(IMyConveyorEndpoint Block, bool Push, long Owner, string Ways), HashSet<IMyConveyorEndpoint>> reached = new();

	private ConveyorGraph<IMyConveyorEndpoint> Graph => graph ??= new(Endpoints, Lines, inTime);
	private IEnumerable<IMyConveyorEndpoint> Endpoints => blocks.OfType<IMyConveyorEndpointBlock>().Select(b => b.ConveyorEndpoint).Where(e => e != null);

	/// <summary>The lowest entity id among the recorded blocks that this one reaches.</summary>
	internal long GasCircuit(MyCubeBlock block)
	{
		if (block is not IMyConveyorEndpointBlock { ConveyorEndpoint: { } endpoint }) return block.EntityId;
		circuits ??= Graph.Lowest(Endpoints.Select(e => (e, e.CubeBlock.EntityId)));
		return circuits[endpoint];
	}

	/// <summary>The same for items that fit the same lines and pass the same sorters: they get to the same blocks.</summary>
	internal string Ways(MyDefinitionId item)
	{
		if (ways.TryGetValue(item, out string way)) return way;
		sorters ??= Graph.Blocks.Select(e => e.CubeBlock).OfType<MyConveyorSorter>().ToArray();
		return ways[item] = MyGridConveyorSystem.NeedsLargeTube(item) + string.Concat(sorters.Select(s => s.IsAllowed(item) ? '1' : '0'));
	}

	/// <summary>MyGridConveyorSystem.CanTransfer, where the owner of the sending block needs access all the way.</summary>
	internal bool CanTransfer(IMyConveyorEndpointBlock block, IMyConveyorEndpointBlock remote, MyDefinitionId item, bool push)
	{
		long owner = (push ? block : remote).ConveyorEndpoint.CubeBlock.OwnerId;
		var key = (block.ConveyorEndpoint, push, owner, Ways(item));
		if (!reached.TryGetValue(key, out var found))
		{
			MyGridConveyorSystem.SetTraversalPlayerId(owner);
			MyGridConveyorSystem.SetTraversalInventoryItemDefinitionId(item);
			bool large = MyGridConveyorSystem.NeedsLargeTube(item);
			reached[key] = found = push ? Graph.Receivers(block.ConveyorEndpoint, large, MyGridConveyorSystem.IsAccessAllowed)
				: Graph.Senders(block.ConveyorEndpoint, large, MyGridConveyorSystem.IsAccessAllowed);
		}
		return found.Contains(remote.ConveyorEndpoint);
	}

	/// <summary>As MyConveyorLine.GetOtherVertex, but without its global switch for the direction, which conveyor updates on
	/// other threads turn around for a moment.</summary>
	private static IEnumerable<(IMyConveyorEndpoint, bool)> Lines(IMyConveyorEndpoint endpoint)
	{
		for (int i = 0; i < endpoint.GetNeighborCount(); i++)
		{
			var edge = endpoint.GetEdge(i);
			IMyConveyorEndpoint other;
			if (edge is not MyConveyorLine line) other = edge?.GetOtherVertex(endpoint);
			else if (!line.IsWorking) continue;
			else if (endpoint == line.GetEndpoint(0))
				other = line.Conductivity is MyObjectBuilder_ConveyorLine.LineConductivity.FULL or MyObjectBuilder_ConveyorLine.LineConductivity.BACKWARD ? line.GetEndpoint(1) : null;
			else other = line.Conductivity is MyObjectBuilder_ConveyorLine.LineConductivity.FULL or MyObjectBuilder_ConveyorLine.LineConductivity.FORWARD ? line.GetEndpoint(0) : null;
			if (other != null) yield return (other, MyGridConveyorSystem.IsConveyorLarge(edge));
		}
	}
}
