# Backend FCM setup (API only)

Mobile app is **out of scope** here — any client that can POST an FCM token to the API will work.

## Already done in code

- Firebase Admin SDK (`FirebaseAdmin` package)
- FCM send on workflow notifications
- Device APIs under `/api/mobile/v1/devices` (+ status + test)
- `Push:Enabled` + credentials path in Development config

## One step left (you must do this)

Firebase does not allow inventing credentials. Download a **service account key** from your Firebase project and place it here:

```text
backend/src/WDAS.Api/secrets/firebase-service-account.json
```

Steps:

1. https://console.firebase.google.com → select/create project  
2. Project settings → **Service accounts** → **Generate new private key**  
3. Save the file exactly as `firebase-service-account.json` in the `secrets` folder above  
4. Restart API (`dotnet run --project src/WDAS.Api`)

Success log:

```text
Firebase Admin initialized for FCM
```

If missing/wrong file:

```text
FCM not configured
```
or
```text
FCM credentials file not found
```

## Config (already set for Development)

```json
"Push": {
  "Enabled": true,
  "FcmCredentialsPath": "secrets/firebase-service-account.json"
}
```

Optional: `"FcmProjectId": "your-project-id"` (usually taken from the JSON automatically).

## Client contract (for your separate mobile app)

### Recommended: register FCM token on login

```https
POST /api/mobile/v1/auth/login
Content-Type: application/json

{
  "username": "approver.one",
  "password": "Approver123!",
  "deviceToken": "<fcm-token>",
  "platform": "android"
}
```

`platform`: `android` | `ios` (defaults to `android` if omitted when token is sent).

### Or register after login

```https
POST /api/mobile/v1/devices
Authorization: Bearer <jwt>
Content-Type: application/json

{ "platform": "android", "deviceToken": "<fcm-token>" }
```

Unregister on logout:

```https
DELETE /api/mobile/v1/devices
Authorization: Bearer <jwt>
Content-Type: application/json

{ "deviceToken": "<fcm-token>" }
```

Check / test:

```https
GET  /api/mobile/v1/devices/status
POST /api/mobile/v1/devices/test
```

## Files

| Path | Purpose |
|---|---|
| `src/WDAS.Api/secrets/README.md` | Drop-in instructions |
| `src/WDAS.Api/secrets/firebase-service-account.example.json` | Shape reference (not a real key) |
| `src/WDAS.Infrastructure/Notifications/FcmPushNotificationSender.cs` | Sends FCM |
| `src/WDAS.Infrastructure/Notifications/FirebaseAppInitializer.cs` | Loads credentials at startup |
| `src/WDAS.Api/Controllers/MobileAppController.cs` | Device endpoints |
