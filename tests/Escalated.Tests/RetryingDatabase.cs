using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Escalated.Tests;

/// <summary>A database whose execution strategy retries, as a host's <c>EnableRetryOnFailure</c> does.</summary>
internal static class RetryingDatabase
{
    public static DbContextOptionsBuilder<T> UseRetries<T>(this DbContextOptionsBuilder<T> options, FailFirstCommit failure) where T : DbContext =>
        options.ReplaceService<IExecutionStrategyFactory, RetryOnceFactory>().AddInterceptors(failure);

    private sealed class TransientFailure : Exception
    {
    }

    /// <summary>Fails the first commit after it is armed.</summary>
    internal sealed class FailFirstCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; } = true;
        public int Commits { get; private set; }

        /// <summary>The commit goes through and only its answer is lost.</summary>
        public bool AnswerLost { get; init; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            Armed && ++Commits == 1 && !AnswerLost ? throw new TransientFailure() : ValueTask.FromResult(result);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            Armed && Commits == 1 && AnswerLost ? throw new TransientFailure() : Task.CompletedTask;
    }

    private sealed class RetryOnceFactory : IExecutionStrategyFactory
    {
        private readonly ExecutionStrategyDependencies _dependencies;

        public RetryOnceFactory(ExecutionStrategyDependencies dependencies) => _dependencies = dependencies;

        public IExecutionStrategy Create() => new RetryOnce(_dependencies);
    }

    private sealed class RetryOnce : ExecutionStrategy
    {
        public RetryOnce(ExecutionStrategyDependencies dependencies) : base(dependencies, 1, TimeSpan.Zero)
        {
        }

        protected override bool ShouldRetryOn(Exception exception) => exception is TransientFailure;
    }
}
