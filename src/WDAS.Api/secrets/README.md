# Drop Firebase credentials here

1. Open [Firebase Console](https://console.firebase.google.com/) → your project  
2. **Project settings** (gear) → **Service accounts** → **Generate new private key**  
3. Rename the downloaded file to:

```text
firebase-service-account.json
```

4. Put it in **this folder** (`WDAS.Api/secrets/`).  
5. Restart the API.

`appsettings.Development.json` already has:

```json
"Push": {
  "Enabled": true,
  "FcmCredentialsPath": "secrets/firebase-service-account.json"
}
```

On successful start you should see: `Firebase Admin initialized for FCM`.

Do **not** commit `firebase-service-account.json` (gitignored).
