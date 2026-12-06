# Local backend

The runnable saga services are in `backend/src`. Start each service in a
separate terminal from the repository root:

```powershell
docker compose -f backend\docker-compose.yml up -d
dotnet run --no-launch-profile --project .\backend\src\inventory_service\InventoryService.csproj -- --urls http://localhost:5102
dotnet run --no-launch-profile --project .\backend\src\payment_service\PaymentService.csproj -- --urls http://localhost:5103
dotnet run --no-launch-profile --project .\backend\src\order_service\OrderService.csproj -- --urls http://localhost:5101
```

They listen on ports 5102, 5103, and 5101 respectively. Start Inventory and
Payment before submitting an order to Order. The active Saga APIs are in
`backend/src`. The original starter service projects are retained under
`backend/legacy/src` and do not expose the Saga endpoints.

The authentication API is in `backend/src/auth_service` and listens on port 5104:

```powershell
dotnet run --no-launch-profile --project .\backend\src\auth_service\AuthService.csproj -- --urls http://localhost:5104
```

Each stateful service uses its own SQLite database in its project directory:
AuthService (`auth.db`), OrderService (`orders.db`), InventoryService
(`inventory.db`), and PaymentService (`payments.db`). Their schemas are created
at startup. Override database locations with `ConnectionStrings__Auth`,
`ConnectionStrings__Orders`, `ConnectionStrings__Inventory`, or
`ConnectionStrings__Payments`. These local database files are ignored by Git.

InventoryService persists its catalog, available/reserved quantities, and
processed-command idempotency results. PaymentService persists payment records
and their idempotency keys, including status changes made by cancellation or
reconciliation endpoints.

Product images come from the public root PNG objects in Firebase Storage.
InventoryService proxies the images to the Flutter client, so browsers do not
need Firebase Storage CORS configuration. The bucket name is configured with
`FirebaseStorage:Bucket` in `appsettings.json` (or
`FirebaseStorage__Bucket` as an environment variable). No Firebase credentials
are needed for these publicly readable images; uploads and admin access remain
separate. If Firebase is unavailable or denies access, images show a placeholder.

Inventory starts each donut at 100 pieces by default. To set individual
starting quantities, edit `Inventory:InitialQuantities` in
`backend/src/inventory_service/appsettings.json`, using the exact donut name as
the key (for example, `"Maple Bacon Crunch": 80`). The startup adjustment
preserves existing reservations/sales: when moving from the old default of 50
to 100, 50 pieces are added to available stock while already reserved pieces
remain deducted. New orders reserve from available stock and therefore reduce
it further. A configured starting quantity below already reserved/sold stock
is rejected rather than creating negative availability.

The services communicate through RabbitMQ using transactional SQLite outboxes
and inbox deduplication. Start RabbitMQ before the three saga services. Each
service has its own `Saga` and `RabbitMq` configuration in `appsettings.json`;
retry count, exponential backoff limits, maximum saga lifetime, command TTL,
watchdog interval, and payment reconciliation interval are configurable there.

PaymentService defaults to a deterministic local fake provider. To exercise
Stripe test mode, set the following PowerShell environment variables before
starting PaymentService:

```powershell
$env:PaymentProvider__Type = "Stripe"
$env:PaymentProvider__Stripe__SecretKey = "sk_test_your_test_secret"
dotnet run --project backend/src/payment_service/PaymentService.csproj -- --urls http://localhost:5103
```

Only a Stripe **test-mode** secret should be used, supplied through the
environment rather than committed to source control. The provider creates and
confirms PaymentIntents with an idempotency key, supports status inquiry and
best-effort cancellation, and uses HTTP retry/circuit-breaker resilience.
When an outcome is unknown, OrderService requests payment cancellation as a
best-effort Saga compensation. PaymentService persists that request, then the
reconciliation worker checks the provider and cancels an unsettled payment or
refunds a confirmed successful one before releasing inventory. If cancellation
cannot be confirmed, the Saga remains in `NeedsAttention` for an operator.
This sample does not move real funds or represent a production-ready payment
integration.

Useful operations endpoints:

- `GET http://localhost:5101/orders/operations/attention`
- `GET http://localhost:5101/orders/operations/inconsistent`
- `GET http://localhost:5101/orders/operations/incidents`
- `GET http://localhost:5101/orders/{orderId}/retries`
- `GET http://localhost:5103/payments/{idempotencyKey}`
- `POST http://localhost:5103/payments/reconcile` for a manual provider-status
  resolution in this local demo.

Order history refreshes periodically while the Flutter screen is open and
provides filters for `NeedsAttention` and `Inconsistent` sagas.

## Simulating a payment failure

This is an opt-in local demo feature. Use the fake payment provider, and set
the following in the OrderService terminal before starting or restarting it:

```powershell
$env:Demo__EnablePaymentSimulation = "true"
dotnet run --project backend/src/order_service/OrderService.csproj -- --urls http://localhost:5101
```

In the cart, select **Simulate payment failure**, choose a scenario, then
press **Place Order**. The order is actually created and affects local stock.
Open **Order history**, expand the order, and inspect its status, failure reason,
and Saga audit trail. The accepted response is not a payment confirmation.

- Temporary failure retries, then cancels the order and releases stock.
- Permanent failure enters `NeedsAttention` and keeps stock reserved.
- Unknown outcome enters `NeedsAttention`; payment cancellation and
  reconciliation are attempted before stock can be released.

Select **No simulation** for normal orders. Scenarios apply only to the
selected order and survive service restarts and watchdog recovery. With the
setting absent or false, the API rejects simulation requests. Do not enable
this public demo capability in production or with a real payment provider.

## Operator access and alerts

Order and Payment operator endpoints and Inventory's direct command/test
endpoints require the same local demo bearer token. Set it in each service's
PowerShell terminal before starting that service:

```powershell
$env:Operations__ApiToken = "replace-with-a-local-demo-token"
```

Send it as `Authorization: Bearer <token>` when calling an operator endpoint.
If the setting is absent, those endpoints return `503`; a missing or invalid
token returns `401`. Public catalog, order creation, and order tracking remain available to the
Flutter client. The token is read from configuration/environment and must not
be committed to `appsettings.json`. This shared-token check is for local
evaluation, not production authentication.

When an incident is persisted, OrderService also writes a structured alert to
its logs: `Warning` for `NeedsAttention` and `Critical` for `Inconsistent`.
Incidents remain queryable from the operator API and Saga events are published
through RabbitMQ.

### Optional email alerts

Email alerts for both incident types are disabled by default. To enable them,
configure an SMTP server supporting STARTTLS and set the variables in the
OrderService terminal before starting it. For example:

```powershell
$env:EmailAlerts__Enabled = "true"
$env:EmailAlerts__Host = "smtp.example.com"
$env:EmailAlerts__Port = "587"
$env:EmailAlerts__Username = "smtp-user"
$env:EmailAlerts__Password = "smtp-app-password"
$env:EmailAlerts__From = "sender@example.com"
$env:EmailAlerts__To = "operator@example.com"
dotnet run --project backend/src/order_service/OrderService.csproj -- --urls http://localhost:5101
```

Replace the example settings with your provider's values; do not commit the
password. For Gmail, an app password requires an account with two-step
verification enabled. If the SMTP server does not require authentication,
omit both username and password. Invalid enabled settings prevent startup.

Each new incident is queued in the same database transaction as the Saga.
The worker retries SMTP failures with backoff; `EmailAlerts:MaxAttempts`
(default 5), `BaseDelayMs` (5000), `MaxDelayMs` (60000), and
`PollIntervalSeconds` (5) are configurable. The protected incidents endpoint
reports `emailStatus` (`Pending`, `Sent`, or `Failed`) and `emailAttempts`;
`null` means email was disabled when the incident was created. Failures are
also logged. Exhausted alerts require operator action; enabling email later
does not send old incidents. Queued alerts resume on restart when enabled.
`Sent` means accepted by the SMTP server, not guaranteed inbox delivery.
A crash after SMTP acceptance but before saving the result may cause a
duplicate; run only one OrderService instance for this demo.

For example, authenticate PowerShell requests like this:

```powershell
$headers = @{ Authorization = "Bearer $env:Operations__ApiToken" }
Invoke-RestMethod http://localhost:5101/orders/operations/attention -Headers $headers
```

Run the end-to-end scenarios from the repository root:

```powershell
dotnet test backend/tests/donut_saga_tests/DonutSaga.Tests.csproj
```

AuthService creates a demo account on first startup if it does not already
exist:

- Email: `test@gmail.com`
- Password: `Test123`

This account is for local evaluation only. User records and authentication
sessions survive service restarts; sessions expire after 30 days. The Flutter
client keeps the current session on the device so reloading the app does not
sign the user out. Signing out revokes the server session. Order saga state is
also persisted in SQLite. Switching to PostgreSQL later requires adding its EF
Core provider and configuring the provider and database connection for each
service.
