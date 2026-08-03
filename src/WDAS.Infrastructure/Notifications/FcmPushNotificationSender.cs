using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WDAS.Application.Abstractions;
using WDAS.Application.Options;

namespace WDAS.Infrastructure.Notifications;

public class FcmPushNotificationSender
{
    private readonly IApplicationDbContext _db;
    private readonly PushOptions _options;
    private readonly ILogger<FcmPushNotificationSender> _logger;

    public FcmPushNotificationSender(
        IApplicationDbContext db,
        IOptions<PushOptions> options,
        ILogger<FcmPushNotificationSender> logger)
    {
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    public async Task SendAsync(int userId, string title, string body, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return;
        }

        if (FirebaseApp.DefaultInstance is null)
        {
            _logger.LogDebug("FCM skipped for user {UserId} — Firebase Admin is not initialized.", userId);
            return;
        }

        var devices = await _db.PushDeviceRegistrations
            .Where(d => d.UserId == userId && d.IsActive)
            .ToListAsync(cancellationToken);

        var tokens = devices
            .Where(d => !PushTokenClassifier.IsExpoToken(d.DeviceToken))
            .Select(d => d.DeviceToken)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (tokens.Count == 0)
        {
            return;
        }

        var messaging = FirebaseMessaging.DefaultInstance;
        var sent = 0;

        foreach (var token in tokens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await messaging.SendAsync(new Message
                {
                    Token = token,
                    Notification = new Notification
                    {
                        Title = title,
                        Body = body
                    },
                    Android = new AndroidConfig
                    {
                        Priority = Priority.High,
                        Notification = new AndroidNotification
                        {
                            Sound = "default"
                        }
                    },
                    Apns = new ApnsConfig
                    {
                        Aps = new Aps
                        {
                            Sound = "default"
                        }
                    }
                }, cancellationToken);
                sent++;
            }
            catch (FirebaseMessagingException ex) when (
                ex.MessagingErrorCode is MessagingErrorCode.Unregistered or MessagingErrorCode.InvalidArgument)
            {
                _logger.LogWarning(ex, "Deactivating invalid FCM token for user {UserId}", userId);
                var device = devices.FirstOrDefault(d => d.DeviceToken == token);
                if (device is not null)
                {
                    device.IsActive = false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "FCM send failed for user {UserId}", userId);
            }
        }

        if (_db is IUnitOfWork unitOfWork)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }

        if (sent > 0)
        {
            _logger.LogInformation("FCM push sent to {Count} device(s) for user {UserId}: {Title}", sent, userId, title);
        }
    }
}
