using FirebaseAdmin;
using Microsoft.Extensions.Options;
using WDAS.Application.Abstractions;
using WDAS.Application.Options;

namespace WDAS.Infrastructure.Notifications;

public sealed class PushInfrastructureStatus : IPushInfrastructureStatus
{
    private readonly PushOptions _options;

    public PushInfrastructureStatus(IOptions<PushOptions> options)
    {
        _options = options.Value;
    }

    public bool IsPushEnabled => _options.Enabled;

    public bool IsFcmConfigured => FirebaseApp.DefaultInstance is not null;
}
