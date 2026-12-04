using MediatR;

namespace Berg.Api.Extensions;

public static class MediatRExtensions
{
    public static void AddMediatR(this WebApplicationBuilder builder)
    {
        builder.Services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssemblyContaining<Program>();
            cfg.NotificationPublisherType = typeof(OpenTelemetryTracingTaskWhenAllPublisher);
            cfg.AddOpenBehavior(typeof(OpenTelemetryTracingBehavior<,>));
        });
    }
}

public class OpenTelemetryTracingTaskWhenAllPublisher(
    ILogger<OpenTelemetryTracingTaskWhenAllPublisher> logger
) : INotificationPublisher
{
    public async Task Publish(IEnumerable<NotificationHandlerExecutor> handlerExecutors, INotification notification, CancellationToken cancellationToken)
    {
        var notificationName = notification.GetType().Name;
        logger.LogTrace("Sending notification of type: {NotificationType}", notificationName);
        using var activity = Constants.BergActivitySource.StartActivity(notificationName);
        // Handlers run sequentially
        foreach (var handler in handlerExecutors)
        {
            await ExecuteHandlerCallback(handler, notification, cancellationToken);
        }
        logger.LogTrace("Finished notification of type: {RequestType}", notificationName);
    }

    private async Task ExecuteHandlerCallback(NotificationHandlerExecutor handler, INotification notification, CancellationToken cancellationToken)
    {
        var handlerName = handler.HandlerInstance.GetType().Name;
        using var activity = Constants.BergActivitySource.StartActivity(handlerName);
        logger.LogTrace("Calling notification handler: {HandlerType}", handlerName);
        try
        {
            await handler.HandlerCallback(notification, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception calling notification handler: {HandlerType}", handlerName);
        }
        activity?.Stop();
    }
}

public class OpenTelemetryTracingBehavior<TRequest, TResponse>(
    ILogger<OpenTelemetryTracingBehavior<TRequest, TResponse>> logger
) : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var requestName = typeof(TRequest).Name;
        using var activity = Constants.BergActivitySource.StartActivity(requestName);
        logger.LogTrace("Sending request of type: {RequestType}", requestName);
        var response = await next();
        activity?.Stop();
        logger.LogTrace("Finished request of type: {RequestType}", requestName);
        return response;
    }
}
