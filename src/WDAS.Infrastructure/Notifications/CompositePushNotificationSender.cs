using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WDAS.Application.Abstractions;
using WDAS.Application.Options;

namespace WDAS.Infrastructure.Notifications;

/// <summary>
/// Routes push delivery to Expo (RN) and/or FCM (Flutter / native) based on registered token shape.
/// </summary>
public class CompositePushNotificationSender : IPushNotificationSender
{
    private readonly PushOptions _options;
    private readonly ExpoPushNotificationSender _expo;
    private readonly FcmPushNotificationSender _fcm;
    private readonly ILogger<CompositePushNotificationSender> _logger;

    public CompositePushNotificationSender(
        IOptions<PushOptions> options,
        ExpoPushNotificationSender expo,
        FcmPushNotificationSender fcm,
        ILogger<CompositePushNotificationSender> logger)
    {
        _options = options.Value;
        _expo = expo;
        _fcm = fcm;
        _logger = logger;
    }

    public async Task SendAsync(int userId, string title, string body, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Push disabled — would send to {UserId}: {Title} - {Body}", userId, title, body);
            return;
        }

        await _expo.SendAsync(userId, title, body, cancellationToken);
        await _fcm.SendAsync(userId, title, body, cancellationToken);
    }
}
