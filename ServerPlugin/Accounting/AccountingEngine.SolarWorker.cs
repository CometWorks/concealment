// Copyright (c) 2026 CometWorks. Extracted from Cluster (MIT origin).
// See ServerPlugin/Accounting/LICENSE and NOTICE for the retained permission notice.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Concealment.Accounting;

internal static partial class AccountingEngine
{
    internal static bool SolarWorkerStep(
        int simulationThread,
        Func<bool> sample,
        int queueTimeoutMs = 100
    )
    {
        if (Thread.CurrentThread.ManagedThreadId != simulationThread)
            return sample();

        // The game thread can participate in the physics loop, but sampling needs a
        // Havok worker. Only unstarted work can be canceled at the read phase boundary.
        var result = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int claimed = 0;
        ParallelTasks.Parallel.Start(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0)
                return;
            try
            {
                result.SetResult(sample());
            }
            catch (Exception error)
            {
                result.SetException(error);
            }
        });
        if (!result.Task.Wait(queueTimeoutMs) && Interlocked.Exchange(ref claimed, 1) == 0)
            throw new TimeoutException(
                "Solar sampling worker did not start during the physics read phase"
            );
        return result.Task.Result;
    }
}
