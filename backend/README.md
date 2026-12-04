# Local backend

The runnable saga services are in `backend/src`. Start each service in a
separate terminal from the repository root:

```powershell
docker compose -f backend/docker-compose.yml up -d
dotnet run --project backend/src/inventory_service/InventoryService.csproj -- --urls http://localhost:5102
dotnet run --project backend/src/payment_service/PaymentService.csproj -- --urls http://localhost:5103
dotnet run --project backend/src/order_service/OrderService.csproj -- --urls http://localhost:5101
```

They listen on ports 5102, 5103, and 5101 respectively. Start Inventory and
Payment before submitting an order to Order. The active Saga APIs are in
`backend/src`. At the repository root, `src/auth_service` is the runnable
authentication API; the other root `src/` service projects are starter
templates and do not expose the Saga endpoints.

The authentication API is in `src/auth_service` and listens on port 5104:

```powershell
dotnet run --project src/auth_service/AuthService.csproj -- --urls http://localhost:5104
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

Run the end-to-end scenarios from the repository root:

```powershell
dotnet test tests/donut_saga_tests/DonutSaga.Tests.csproj -p:BaseOutputPath=.temp-e2e-build\
```

AuthService creates a demo account on first startup if it does not already
exist:

- Email: `test@gmail.com`
- Password: `Test123`

This account is for local evaluation only. User records and order saga state
survive service restarts; bearer tokens remain in memory and must be obtained
again by signing in. SQLite keeps local setup simple. Switching to PostgreSQL
later requires adding its EF Core provider and configuring the provider and
database connection for each service.
