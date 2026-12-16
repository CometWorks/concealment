namespace ParallelTasks;

static class Parallel
{
    internal static int Starts;
    internal static bool Defer;
    internal static Action Pending;

    public static void Start(Action work)
    {
        Interlocked.Increment(ref Starts);
        if (Defer)
            Pending = work;
        else
            new Thread(() => work()).Start();
    }
}
