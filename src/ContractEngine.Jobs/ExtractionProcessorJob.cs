using ContractEngine.Core.Interfaces;
using ContractEngine.Core.Observability;
using ContractEngine.Core.Services;
using ContractEngine.Infrastructure.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace ContractEngine.Jobs;

/// <summary>
/// Quartz-facing wrapper that processes queued extraction jobs every 5 minutes (cron
/// <c>0 */5 * * * ?</c>). Picks up <c>EXTRACTION_BATCH_SIZE</c> (default 5) queued jobs
/// cross-tenant via <see cref="IExtractionJobRepository.ListQueuedAsync"/>, then resolves
/// each job's tenant before calling <see cref="ExtractionService.ExecuteExtractionAsync"/>.
///
/// <para>Registered by <c>AddContractEngineJobs</c> in <see cref="ServiceRegistration"/>. Runs
/// only when the <c>JOBS_ENABLED</c> config key is not <c>false</c>.</para>
///
/// <para><see cref="DisallowConcurrentExecution"/> guards against overlapping fires.</para>
/// </summary>
[DisallowConcurrentExecution]
public sealed class ExtractionProcessorJob : IJob
{
    private readonly IServiceProvider _rootProvider;
    private readonly ILogger<ExtractionProcessorJob> _logger;
    private readonly int _batchSize;

    public ExtractionProcessorJob(
        IServiceProvider rootProvider,
        ILogger<ExtractionProcessorJob> logger,
        IConfiguration configuration)
    {
        _rootProvider = rootProvider;
        _logger = logger;
        _batchSize = Math.Clamp(configuration.GetValue("EXTRACTION_BATCH_SIZE", defaultValue: 5), 1, 100);
    }

    public async Task Execute(IJobExecutionContext context)
    {
        _logger.LogInformation(
            "ExtractionProcessorJob fired at {FireTimeUtc}", context.FireTimeUtc);

        int processed = 0;
        int totalObligations = 0;
        int errors = 0;

        try
        {
            // Use a root-level scope to pick up queued jobs cross-tenant.
            IReadOnlyList<Core.Models.ExtractionJob> queuedJobs;
            using (var pickupScope = _rootProvider.CreateScope())
            {
                var jobRepo = pickupScope.ServiceProvider
                    .GetRequiredService<IExtractionJobRepository>();
                queuedJobs = await jobRepo.ListQueuedAsync(
                    _batchSize, context.CancellationToken);
            }

            if (queuedJobs.Count == 0)
            {
                _logger.LogDebug("ExtractionProcessorJob: no queued jobs found");
                return;
            }

            foreach (var job in queuedJobs)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // Each job gets its own scope with the correct tenant resolved.
                    using var scope = _rootProvider.CreateScope();
                    var sp = scope.ServiceProvider;

                    // Resolve tenant context for this job's tenant.
                    var tenantAccessor = sp.GetRequiredService<TenantContextAccessor>();
                    tenantAccessor.Resolve(job.TenantId);

                    var extractionService = sp.GetRequiredService<ExtractionService>();
                    await extractionService.ExecuteExtractionAsync(
                        job, context.CancellationToken);

                    processed++;
                    totalObligations += job.ObligationsFound;
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors++;
                    var sanitizedError = ErrorSanitizer.Sanitize(ex.Message);
                    _logger.LogError(
                        "ExtractionProcessorJob: job {JobId} for tenant {TenantId} failed ({ExceptionType}): {Message}",
                        job.Id, job.TenantId, ex.GetType().Name, sanitizedError);

                    // Mark the job as Failed if the service didn't already.
                    if (job.Status != Core.Enums.ExtractionStatus.Failed)
                    {
                        try
                        {
                            using var errorScope = _rootProvider.CreateScope();
                            var errorTenant = errorScope.ServiceProvider
                                .GetRequiredService<TenantContextAccessor>();
                            errorTenant.Resolve(job.TenantId);
                            var errorRepo = errorScope.ServiceProvider
                                .GetRequiredService<IExtractionJobRepository>();
                            job.Status = Core.Enums.ExtractionStatus.Failed;
                            job.ErrorMessage = sanitizedError;
                            job.CompletedAt = DateTime.UtcNow;
                            job.RetryCount++;
                            await errorRepo.UpdateAsync(job, CancellationToken.None);
                        }
                        catch (Exception updateEx)
                        {
                            _logger.LogError(
                                "ExtractionProcessorJob: failed to update job {JobId} status ({ExceptionType}): {Message}",
                                job.Id, updateEx.GetType().Name, ErrorSanitizer.Sanitize(updateEx.Message));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "ExtractionProcessorJob failed ({ExceptionType}): {Message}",
                ex.GetType().Name, ErrorSanitizer.Sanitize(ex.Message));
            throw;
        }

        _logger.LogInformation(
            "ExtractionProcessorJob completed: {Processed} processed, {Obligations} obligations found, {Errors} errors",
            processed, totalObligations, errors);
    }
}
