namespace WDAS.Infrastructure.Notifications;

internal static class PushTokenClassifier
{
    public static bool IsExpoToken(string token) =>
        token.StartsWith("ExponentPushToken[", StringComparison.OrdinalIgnoreCase) ||
        token.StartsWith("ExpoPushToken[", StringComparison.OrdinalIgnoreCase);
}
