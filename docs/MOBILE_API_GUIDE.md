# VeriFlow Mobile API Guide

Mobile app screens: **Approval Inbox**, **Reviewer Inbox**, **History**.  
Base URL prefix: `/api/mobile/v1`  
Auth: JWT Bearer token from login (same tokens as web).

---

## Quick endpoint map

| Screen / action | Method | Path | Auth |
|---|---|---|---|
| Login | `POST` | `/api/mobile/v1/auth/login` | Anonymous |
| Dashboard | `GET` | `/api/mobile/v1/dashboard` | Bearer |
| Approval Inbox | `GET` | `/api/mobile/v1/approvals` | Bearer |
| Approve | `POST` | `/api/mobile/v1/approvals/{stepId}/approve` | Bearer |
| Reject | `POST` | `/api/mobile/v1/approvals/{stepId}/reject` | Bearer |
| Reviewer Inbox | `GET` | `/api/mobile/v1/reviews` | Bearer |
| Complete review | `POST` | `/api/mobile/v1/reviews/{documentId}/complete` | Bearer |
| History | `GET` | `/api/mobile/v1/history?query=&skip=0&take=50` | Bearer |
| Register push device (FCM/Expo) | `POST` | `/api/mobile/v1/devices` | Bearer |
| Unregister push device | `DELETE` | `/api/mobile/v1/devices` | Bearer |
| Push status | `GET` | `/api/mobile/v1/devices/status` | Bearer |
| Test push | `POST` | `/api/mobile/v1/devices/test` | Bearer |

Legacy helpers (still available):

| Action | Method | Path |
|---|---|---|
| Register device | `POST` | `/api/mobile/devices` |
| Unregister device | `DELETE` | `/api/mobile/devices` |
| Step-up check | `GET` | `/api/mobile/documents/{documentId}/step-up` |

---

## Suggested mobile flow

```text
1. POST /auth/login  →  save accessToken + capabilities
2. GET  /dashboard   →  badge counts + recent lists
3. Tab: Approval Inbox  → GET /approvals
      → open item → POST /approvals/{activeStepId}/approve|reject
4. Tab: Reviewer Inbox  → GET /reviews
      → open item → POST /reviews/{documentId}/complete
5. Tab: History         → GET /history
```

**Important:** For approve/reject, use `activeStepId` from the inbox item (not `documentId`).

### Login body

```json
{
  "username": "approver.one",
  "password": "Approver123!",
  "deviceToken": "<fcm-token-from-mobile>",
  "platform": "android"
}
```

`deviceToken` / `platform` are **optional**. When present, the device is registered for push in the same login call (no separate `/devices` call needed).

### Reject / complete-review body

```json
{ "comment": "Needs budget clarification" }
```

Reject requires a non-empty `comment`.

### Capabilities in login/dashboard

- `canApprove` — show Approval Inbox  
- `canReview` — show Reviewer Inbox (any user may be assigned as reviewer)  
- `canViewHistory` — show History  

History visibility (server-enforced):

- Normal user → own documents only  
- Department Admin → department users  
- SuperAdmin / Auditor → all  

---

## New files (mobile app API)

| File | Role |
|---|---|
| [`WDAS.Api/Controllers/MobileAppController.cs`](../src/WDAS.Api/Controllers/MobileAppController.cs) | https endpoints under `/api/mobile/v1`. Thin controller — no business logic. |
| [`WDAS.Application/Services/MobileAppService.cs`](../src/WDAS.Application/Services/MobileAppService.cs) | Mobile facade: maps login/dashboard/inbox/actions/history onto existing services. |
| [`WDAS.Application/Models/MobileAppDtos.cs`](../src/WDAS.Application/Models/MobileAppDtos.cs) | Lean request/response DTOs for the app. |
| [`WDAS.Application/DependencyInjection.cs`](../src/WDAS.Application/DependencyInjection.cs) | Registers `MobileAppService` in DI. |
| [`docs/MOBILE_API_GUIDE.md`](MOBILE_API_GUIDE.md) | This guide. |

---

## Existing backend files the mobile API uses

### API layer (`WDAS.Api`)

| File | Kaam |
|---|---|
| `Program.cs` | App startup: DI, JWT auth, Swagger, middleware, Kestrel. |
| `Controllers/AuthController.cs` | Web login (`/api/auth/login`). Mobile reuses the same `AuthService` via `MobileAppService`. |
| `Controllers/Phase2Controllers.cs` | Web dashboard + repository controllers. Mobile history/inbox reuse their services. |
| `Controllers/Phase3Controllers.cs` | Search, audit export, **legacy** `MobileController` (devices + step-up). |
| `Controllers/DocumentsController.cs` | Web document + workflow-step approve/reject + complete-review. Mobile actions call the same services. |
| `Controllers/MobileAppController.cs` | **New** mobile v1 API surface. |
| `Middleware/ExceptionHandlingMiddleware.cs` | Domain errors → JSON `{ "error": "..." }` (often https 400). |
| `Middleware/RequestResponseLoggingMiddleware.cs` | Serilog request/response logging. |
| `Properties/launchSettings.json` | Dev URLs (e.g. `https://0.0.0.0:5110`). |

### Application layer (`WDAS.Application`)

| File | Kaam |
|---|---|
| `Services/AuthService.cs` | Username/password login, JWT issue, user summary + permissions. |
| `Services/DashboardService.cs` | Personal pending approvals + “for review” list. |
| `Services/WorkflowEngineService.cs` | Approve / reject / return / comment on a **workflow step**. |
| `Services/DocumentService.cs` | Document CRUD + `CompleteReviewerReviewAsync`. |
| `Services/SearchService.cs` | Search + **repository/history** with per-user / dept visibility. |
| `Services/MobileAppService.cs` | **New** orchestration for mobile screens. |
| `Services/MobileService.cs` | Push device registration + step-up challenge (inside `ReportingService.cs` file historically). |
| `Services/FinalizationService.cs` | Finalize docs + archive get/download (web History detail). |
| `Models/MobileAppDtos.cs` | **New** mobile DTOs. |
| `Models/AuthDtos.cs` | `LoginRequest` / `LoginResponse` / `UserSummaryDto`. |
| `Models/Phase2Dtos.cs` | Dashboard item DTOs. |
| `Models/Phase3Dtos.cs` | Search + device/step-up DTOs. |
| `Models/DocumentDtos.cs` | `WorkflowActionRequest`, `CompleteReviewerReviewRequest`, `DocumentDto`. |
| `PermissionCatalog.cs` | Permission keys (`nav.inbox`, `documents.approve`, `nav.repository`, …). |
| `RoleNames.cs` | Role codes: `Approver`, `MakerOwner`, `DepartmentAdmin`, … |
| `Abstractions/ICurrentUserService.cs` | Current user id, roles, department, permissions from JWT + DB. |
| `Abstractions/IApplicationDbContext.cs` | EF DbContext abstraction used by services. |
| `DependencyInjection.cs` | Registers all application services. |

### Domain (`WDAS.Domain`)

| File / area | Kaam |
|---|---|
| `Entities/Document.cs` | Document aggregate (status, owner, department, archive id). |
| `Entities/User.cs` | User + department + roles. |
| `Entities/WorkflowStep.cs` | Approval step — `stepId` used by approve/reject. |
| `Entities/RepositoryDocument.cs` | Finalized archive snapshot. |
| `Enums/DocumentStatus.cs` | Draft, InApproval, Rejected, Finalized, PendingReviewerReview, … |
| `Exceptions/DomainException.cs` | Business-rule failures surfaced to the API. |

### Infrastructure (`WDAS.Infrastructure`)

| File / area | Kaam |
|---|---|
| `DependencyInjection.cs` | EF, JWT, identity, permission policies (`perm:*`). |
| `Identity/JwtTokenService.cs` | Builds access tokens (user id, roles, `department_id`). |
| `Identity/CurrentUserService.cs` | Reads claims + loads permissions. |
| `Identity/DevIdentityProvider.cs` | Dev seed users (`approver.one`, `maker.owner`, …). |
| `Persistence/WdasDbContext.cs` | EF Core database context. |
| `Seeding/*` | Bootstrap roles, permissions, sample users. |

---

## Sample curl

```bash
# Login
curl -s -X POST https://localhost:5110/api/mobile/v1/auth/login \
  -H "Content-Type: application/json" \
  -d "{\"username\":\"approver.one\",\"password\":\"Approver123!\"}"

# Dashboard (replace TOKEN)
curl -s https://localhost:5110/api/mobile/v1/dashboard \
  -H "Authorization: Bearer TOKEN"

# Approvals
curl -s https://localhost:5110/api/mobile/v1/approvals \
  -H "Authorization: Bearer TOKEN"

# Approve step 12
curl -s -X POST https://localhost:5110/api/mobile/v1/approvals/12/approve \
  -H "Authorization: Bearer TOKEN" \
  -H "Content-Type: application/json" \
  -d "{\"comment\":\"Looks good\"}"

# Reviews
curl -s https://localhost:5110/api/mobile/v1/reviews \
  -H "Authorization: Bearer TOKEN"

# History
curl -s "https://localhost:5110/api/mobile/v1/history?take=50" \
  -H "Authorization: Bearer TOKEN"
```

---

## Dev test users (seed)

| Username | Password | Typical mobile use |
|---|---|---|
| `approver.one` | `Approver123!` | Approval Inbox + History |
| `approver.two` | `Approver123!` | Approval Inbox + History |
| `maker.owner` | `Owner123!` | Reviewer Inbox (if assigned) + History |
| `finance.admin` | `Finance123!` | Dept History + approvals |
| `veriflow.admin` | `VeriFlow@Admin2026!` | Super admin (all) |

Swagger: run the API and open `/swagger` — look for **MobileApp**.
