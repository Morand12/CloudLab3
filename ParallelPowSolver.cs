using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DC.Compute;

public sealed class ParallelPowSolver : IPowSolver
{
    private const int TaskCount = 100;
    private const int BatchSize = 4096;

    public async Task<PowResult> SolveAsync(string seed, int difficultyBits, int workerCount,
        IProgress<PowProgress>? progress, CancellationToken cancellationToken, PowTelemetry? telemetry = null)
    {
        if (seed is null || seed.Length != 6)
            throw new ArgumentException("Seed must contain six decimal digits.", nameof(seed));
        foreach (char character in seed)
            if (character < '0' || character > '9')
                throw new ArgumentException("Seed must contain six decimal digits.", nameof(seed));
        if (difficultyBits < 1 || difficultyBits > 24)
            throw new ArgumentOutOfRangeException(nameof(difficultyBits));
        if (workerCount < 1 || workerCount > TaskCount)
            throw new ArgumentOutOfRangeException(nameof(workerCount));

        var solutions = new PowSolution[TaskCount];
        int nextId = -1;
        int completed = 0;
        long totalAttempts = 0;
        var workers = new Task[workerCount];
        var timer = Stopwatch.StartNew();

        // Воркеры берут по одной задаче, а не получают фиксированные группы заранее.
        // Когда задача закончилась, воркер сразу забирает следующий свободный ID.
        void Work(int lane)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (!cancellationToken.IsCancellationRequested)
            {
                int taskId = Interlocked.Increment(ref nextId);
                if (taskId >= TaskCount) return;

                int workLane = telemetry?.BeginWork(taskId, lane) ?? -1;
                try
                {
                    progress?.Report(new PowProgress(taskId, null,
                        Volatile.Read(ref completed), Interlocked.Read(ref totalAttempts)));
                    var (nonce, attempts) = SolvePuzzle(seed, taskId, difficultyBits, sha,
                        cancellationToken, telemetry, workLane);
                    var solution = new PowSolution(taskId, nonce);
                    solutions[taskId] = solution;
                    telemetry?.Solved(taskId);
                    long hashes = Interlocked.Add(ref totalAttempts, attempts);
                    int count = Interlocked.Increment(ref completed);
                    progress?.Report(new PowProgress(taskId, solution, count, hashes));
                }
                finally
                {
                    telemetry?.EndWork(workLane);
                }
            }
        }

        telemetry?.Start();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < workers.Length; i++)
            {
                int lane = i;
                // Отдельные потоки для долгих вычислений не блокируют WPF и пул потоков.
                workers[i] = Task.Factory.StartNew(() => Work(lane), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            // При отмене сначала дожидаемся всех воркеров, затем возвращаем отмену в UI.
            await Task.WhenAll(workers).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new PowResult(Array.AsReadOnly(solutions), timer.Elapsed,
                completed, workerCount, totalAttempts);
        }
        finally
        {
            telemetry?.Finish();
        }
    }

    private static (ulong Nonce, long Attempts) SolvePuzzle(string seed, int taskId,
        int difficultyBits, IncrementalHash sha, CancellationToken token,
        PowTelemetry? telemetry, int lane)
    {
        // Префикс кодируется один раз на задачу. В цикле дописываются только цифры nonce.
        byte[] prefix = Encoding.UTF8.GetBytes(FormattableString.Invariant($"BSU-POW-1|{seed}|{taskId}|"));
        Span<byte> message = stackalloc byte[prefix.Length + 20];
        prefix.AsSpan().CopyTo(message);
        Span<byte> hash = stackalloc byte[32];
        int shift = 24 - difficultyBits;
        long attempts = 0;
        long reported = 0;

        try
        {
            for (ulong nonce = 0; ; nonce++)
            {
                if ((nonce & (BatchSize - 1UL)) == 0)
                    token.ThrowIfCancellationRequested();
                if (!Utf8Formatter.TryFormat(nonce, message[prefix.Length..], out int digits))
                    throw new InvalidOperationException("Nonce does not fit in the buffer.");

                // Переиспользуем SHA-256 и два буфера. GetHashAndReset начинает чистый хеш.
                sha.AppendData(message[..(prefix.Length + digits)]);
                sha.GetHashAndReset(hash);
                attempts++;
                if (telemetry is not null && attempts - reported == BatchSize)
                {
                    telemetry.AddAttempts(lane, taskId, BatchSize);
                    reported = attempts;
                }

                // Сложность до 24 бит: достаточно трёх первых байтов в сетевом порядке.
                int head = (hash[0] << 16) | (hash[1] << 8) | hash[2];
                if ((head >> shift) == 0) return (nonce, attempts);
                if (nonce == ulong.MaxValue)
                    throw new InvalidOperationException($"No nonce found for task {taskId}.");
            }
        }
        finally
        {
            telemetry?.AddAttempts(lane, taskId, attempts - reported);
        }
    }
}
