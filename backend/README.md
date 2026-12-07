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
Start Docker Desktop first. If RabbitMQ is unavailable, an accepted order
remains pending and can eventually enter `NeedsAttention` after watchdog
timeouts; it has not necessarily reached payment. Starting RabbitMQ later may
deliver already queued messages for earlier orders. Review their audit trails
and incidents before deciding how to resolve them; do not assume they succeeded.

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
When an outcome is unknown, the Saga enters `NeedsAttention`. PaymentService
can continue provider-status inquiry independently, but the Saga records late
events without advancing. An operator can request best-effort cancellation
through PaymentService and must verify the payment and reservation before
resuming inventory compensation. If cancellation cannot be confirmed, the Saga
remains in `NeedsAttention`.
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
The audit trail includes watchdog, inventory, and payment retry scheduling;
the protected retries endpoint returns these entries. Retry events may arrive
after a later state change because delivery is asynchronous.
RabbitMQ messages returned as unroutable remain in the outbox for retry.
External consumers of the `saga.needs-attention` and `saga.inconsistent`
events must bind durable queues for those routing keys.

## Simulating a payment failure

This is an opt-in local demo feature. Use the fake payment provider. Stop the
running OrderService, then set the variable and restart it in the same
PowerShell terminal from the repository root:

```powershell
$env:Demo__EnablePaymentSimulation = "true"
dotnet run --no-launch-profile --project .\backend\src\order_service\OrderService.csproj -- --urls http://localhost:5101
```

In the cart, select **Simulate payment failure**, choose a scenario, then
press **Place Order**. The order is actually created and affects local stock.
Open **Order history**, expand the order, and inspect its status, failure reason,
and Saga audit trail. The accepted response is not a payment confirmation.
If the setting is missing, the server rejects the request before creating an
order, so nothing appears in Order history and the cart remains unchanged.

- Temporary failure retries, then cancels the order and releases stock.
- Confirmed permanent payment decline releases stock and cancels the order.
- Unknown outcome enters `NeedsAttention` and keeps stock reserved until an
  operator verifies the payment and resumes compensation.

Select **No simulation** for normal orders. Scenarios apply only to the
selected order and survive service restarts and watchdog recovery. With the
setting absent or false, the API rejects simulation requests. Do not enable
this public demo capability in production or with a real payment provider.

The watchdog stops scheduling Saga retries in `NeedsAttention`; unpublished
OrderService commands are cancelled on escalation, and late events are recorded
without advancing the Saga. Commands already being published, brokered, or
scheduled by other services can still be in flight; their results require
review. Provider-status inquiry and alert delivery continue independently.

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

### Resuming inventory compensation

After checking the payment provider and inventory reservation, an operator can
resume compensation for an order in `NeedsAttention` or `Inconsistent`. Do not
confirm `paymentNotChargedConfirmed` until the payment is known to have failed
or cancellation/refund is confirmed. A pending or unknown PSP response is not
confirmation. `InventoryReleased` (value `4`) starts the release command; it
does not claim the release has already succeeded. The order becomes `Cancelled`
only after InventoryService reports success. A failed release returns the Saga
to `NeedsAttention`. An explicit operator resume resets the retry counter and
starts a new configured processing window; automatic retries never extend it.

```powershell
$orderId = "replace-with-order-id"
$body = @{
    targetState = 4
    operatorNote = "Verified payment cancellation and inventory reservation"
    paymentNotChargedConfirmed = $true
    inventoryReservationConfirmed = $true
} | ConvertTo-Json
Invoke-RestMethod -Method Post "http://localhost:5101/orders/$orderId/resolve-attention" `
    -Headers $headers -ContentType "application/json" -Body $body
```

The Inventory service verifies that the Saga has a recorded reservation and
uses the original release idempotency key. A repeat release republishes its
previous outcome without releasing stock twice. To close an order directly as
`Cancelled` (value `5`), the operator must instead confirm both
`paymentNotChargedConfirmed` and `noInventoryReservationConfirmed`; checking
only the Saga state is not sufficient because an earlier command may still be
in flight. `Completed` and `Inconsistent` remain operator decisions requiring
an explanatory note.

Best-effort cancellation is available through the protected
`POST /payments/commands/cancel` endpoint. For an order with a non-null
`paymentIdempotencyKey`, an operator may request it as follows:

```powershell
$order = Invoke-RestMethod "http://localhost:5101/orders/$orderId"
$now = [DateTimeOffset]::UtcNow
$cancel = @{
    messageId = [guid]::NewGuid().ToString()
    sagaId = $order.sagaId
    createdAt = $now.ToString("o")
    expiresAt = $now.AddMinutes(1).ToString("o")
    idempotencyKey = "cancel-pay:$($order.sagaId)"
    retryCount = 0
    payload = @{
        orderId = $order.orderId
        paymentIdempotencyKey = $order.paymentIdempotencyKey
        reason = "Operator-requested best-effort cancellation"
        isBestEffort = $true
    }
} | ConvertTo-Json
Invoke-RestMethod -Method Post http://localhost:5103/payments/commands/cancel `
    -Headers $headers -ContentType "application/json" -Body $cancel
```

Check the returned outcome and `GET /payments/{idempotencyKey}`; requesting
cancellation does not prove that the provider has cancelled or refunded the
payment. PaymentService may continue reconciling an operator-requested
cancellation, while the Saga remains paused.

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
