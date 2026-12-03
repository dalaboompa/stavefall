namespace Stavefall.Midi.Interop;

/// <summary>Lightweight, re-entrant mutual exclusion gate for WinMM device lifecycle transitions.</summary>
internal sealed class ReentrantSpinGate
{
    private int _ownerThreadId;
    private int _recursionCount;

    public Scope EnterScope()
    {
        Enter();
        return new Scope(this);
    }

    public void Enter()
    {
        int tid = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _ownerThreadId) == tid)
        {
            _recursionCount++;
            return;
        }

        if (Interlocked.CompareExchange(ref _ownerThreadId, tid, 0) != 0)
        {
            int yieldCount = 0;
            var spin = default(SpinWait);
            while (Interlocked.CompareExchange(ref _ownerThreadId, tid, 0) != 0)
            {
                if (!spin.NextSpinWillYield)
                {
                    spin.SpinOnce();
                }
                else if (yieldCount < 4)
                {
                    yieldCount++;
                    Thread.Yield();
                }
                else
                {
                    Thread.Sleep(1);
                }
            }
        }

        _recursionCount = 1;
    }

    public void Exit()
    {
        if (Volatile.Read(ref _ownerThreadId) != Environment.CurrentManagedThreadId)
        {
            throw new SynchronizationLockException("ReentrantSpinGate.Exit called by a thread that does not own the gate.");
        }

        if (--_recursionCount == 0)
        {
            Volatile.Write(ref _ownerThreadId, 0);
        }
    }

    internal readonly ref struct Scope(ReentrantSpinGate gate)
    {
        public void Dispose() => gate.Exit();
    }
}
