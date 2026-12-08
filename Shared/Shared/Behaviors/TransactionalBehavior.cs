using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Shared.CQRS;
using Shared.Data;
using Shared.Exceptions;

namespace Shared.Behaviors;

public class TransactionalBehavior<TRequest, TResponse>(
    IServiceProvider serviceProvider,
    ILogger<TransactionalBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull, IRequest<TResponse>
    where TResponse : notnull

{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        TResponse? response = default;

        // Get the UOW type from the command's marker interface
        var transactionalInterface = typeof(TRequest)
            .GetInterfaces()
            .FirstOrDefault(i =>
                i.IsGenericType &&
                i.GetGenericTypeDefinition() == typeof(ITransactionalCommand<>));

        if (transactionalInterface == null)
            // Not a transactional command, proceed without transaction
            return await next(cancellationToken);

        var unitOfWorkType = transactionalInterface.GetGenericArguments()[0];

        if (serviceProvider.GetService(unitOfWorkType) is not IUnitOfWork unitOfWork)
        {
            logger.LogWarning("[TRANSACTION] No UnitOfWork found for transactional command {Command}",
                typeof(TRequest).Name);
            return await next(cancellationToken);
        }

        logger.LogDebug("[TRANSACTION] Beginning transaction for command {Command}", typeof(TRequest).Name);

        if (unitOfWork.HasActiveTransaction)
        {
            logger.LogWarning(
                "[TRANSACTION] An active transaction already exists for command {Command}, proceeding without starting a new one",
                typeof(TRequest).Name);
            return await next(cancellationToken);
        }

        var strategy = unitOfWork.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            try
            {
                await unitOfWork.BeginTransactionAsync(cancellationToken);

                response = await next(cancellationToken);

                await unitOfWork.SaveChangesAsync(cancellationToken);
                await unitOfWork.CommitTransactionAsync(cancellationToken);

                logger.LogDebug("[TRANSACTION] Committed transaction for command {Command}",
                    typeof(TRequest).Name);
            }
            catch (Exception e)
            {
                logger.Log(e is ConflictException ? LogLevel.Warning : LogLevel.Error, e,
                    "[TRANSACTION] Rolling back transaction for command {Command} due to error: {Error}",
                    typeof(TRequest).Name, e.Message);
                try
                {
                    await unitOfWork.RollbackTransactionAsync(cancellationToken);
                }
                catch (Exception rollbackException)
                {
                    logger.LogError(rollbackException,
                        "[TRANSACTION] Failed to rollback transaction for command {Command}: {Error}",
                        typeof(TRequest).Name, rollbackException.Message);
                }

                throw;
            }
        });

        return response!;
    }
}