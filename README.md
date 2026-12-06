# Donut Delivery

Donut Delivery is a Flutter donut shop demo backed by ASP.NET Core services. It
combines a browsable catalog and checkout flow with an asynchronous order Saga
that demonstrates eventual consistency across Order, Inventory, and Payment
services.

> **Project status:** This is a local-development and interview/demo project,
> not a production commerce or payment system. The Payment service uses a fake
> provider by default; Stripe integration is intended for test mode only.

## Screenshots

<p align="center">
  <img width="340" alt="Donut Delivery app screen" src="https://github.com/user-attachments/assets/bf545d24-d698-4746-a967-e4ad502285e9" />
  &nbsp;&nbsp;
  <img width="340" alt="Donut Delivery app screen" src="https://github.com/user-attachments/assets/4fc90a75-0565-4767-966e-bfa8124ff33e" />
  &nbsp;&nbsp;
  <img width="700" alt="image" src="https://github.com/user-attachments/assets/ca413fc4-490d-49cb-a9c1-2783e3334717" />
  &nbsp;&nbsp;
  <img width="700" alt="image" src="https://github.com/user-attachments/assets/d60b7ccf-3a50-48cc-88e0-12be9fcfb413" />
  &nbsp;&nbsp;
  <img width="340" alt="image" src="https://github.com/user-attachments/assets/c5c5d41f-18c1-4bb1-bd1b-0c3c4c24cec3" />
  &nbsp;&nbsp;
  <img width="340" alt="image" src="https://github.com/user-attachments/assets/8159c67c-5dcb-4d71-ac3e-f1bd4313cbf3" />


</p>

## What the app does

- Browse the donut catalog, view product details, and see nutritional macros.
- Register, sign in, and sign out using the local AuthService.
- Add products to a session-based cart and submit an order.
- Track orders and their Saga audit trail in the order history screen.
- View `NeedsAttention` and `Inconsistent` orders using the history filters.
- Follow successful, compensated, and operator-attention Saga outcomes.

## Architecture

The Flutter client calls AuthService for accounts, InventoryService for the
catalog, and OrderService to submit and track orders. Order, Inventory, and
Payment then coordinate asynchronously through RabbitMQ. Each service persists
its own state in a separate SQLite database; there is no distributed database
transaction.

```mermaid
flowchart LR
    Client[Flutter client]
    Auth[AuthService]
    Order[Order Service]
    Inventory[Inventory Service]
    Payment[Payment Service]
    Broker[(RabbitMQ)]
    AuthDb[(auth.db)]
    OrderDb[(orders.db)]
    InventoryDb[(inventory.db)]
    PaymentDb[(payments.db)]

    Client -->|register / sign in| Auth
    Client -->|read catalog| Inventory
    Client -->|submit / track order| Order
    Auth --> AuthDb
    Order --> OrderDb
    Inventory --> InventoryDb
    Payment --> PaymentDb
    Order <--> Broker
    Inventory <--> Broker
    Payment <--> Broker
```

### Successful order

1. OrderService accepts the order and stores the Saga plus an inventory command
   in its outbox.
2. InventoryService reserves the requested stock in its own database and
   publishes an `InventoryReserved` event.
3. OrderService receives the event and sends a payment command.
4. PaymentService processes the payment and publishes its result.
5. OrderService records the final `Completed` state.

### Failure and recovery

- If stock is unavailable, the order is cancelled without charging the customer.
- If payment fails transiently, it can be retried; a confirmed failure triggers
  an inventory-release compensation and the order is cancelled.
- Unknown payment outcomes and permanent business errors move the Saga to
  `NeedsAttention` rather than retrying indefinitely.
- A watchdog checks timed-out, non-terminal Sagas and re-schedules recovery
  commands. If recovery is exhausted or the Saga lifetime expires, the Saga is
  escalated for review.
- Conflicting events after a terminal state are persisted as incidents and
  exposed through operator endpoints.

The service messaging infrastructure uses transactional outboxes and inbox
deduplication. Command TTLs, retry limits, exponential backoff, jitter, Saga
lifetime, and worker intervals are configurable. See
[`backend/README.md`](./backend/README.md) for implementation and API details.

### Order Saga sequence

The client receives `202 Accepted` when the order is persisted, not when
payment is complete. All commands and events between the three Saga services
are delivered asynchronously through RabbitMQ.

```mermaid
sequenceDiagram
    autonumber
    actor Customer
    participant App as Flutter
    participant Order as OrderService
    participant MQ as RabbitMQ
    participant Inventory as InventoryService
    participant Payment as PaymentService

    Customer->>App: Place order
    App->>Order: POST /orders
    Order->>Order: Save order, Saga and reserve command
    Order-->>App: 202 Accepted with order ID
    Order->>MQ: inventory.reserve
    MQ-->>Inventory: Reserve inventory
    Inventory->>Inventory: Reserve stock in inventory database
    alt Reservation fails
        Inventory->>MQ: inventory.reserve.failed
        MQ-->>Order: InventoryReservationFailedEvent
        Order->>Order: Save Cancelled
    else Stock reserved
        Inventory->>MQ: inventory.reserved
        MQ-->>Order: InventoryReservedEvent
        Order->>Order: Save InventoryReserved and payment command
        Order->>MQ: payment.process
        MQ-->>Payment: Process payment
        Payment->>Payment: Process payment and save result
        alt Payment succeeds
            Payment->>MQ: payment.completed
            MQ-->>Order: PaymentCompletedEvent
            Order->>Order: Save Completed
        else Known transient failure after retries
            Payment->>MQ: payment.failed
            MQ-->>Order: PaymentFailedEvent
            Order->>Order: Save InventoryReleased and release command
            Order->>MQ: inventory.release
            MQ-->>Inventory: Release inventory
            Inventory->>Inventory: Attempt to restore reserved stock
            Inventory->>MQ: inventory.released
            MQ-->>Order: InventoryReleasedEvent
            Order->>Order: Save Cancelled or NeedsAttention
        else Unknown outcome or permanent business error
            Payment->>MQ: payment.failed
            MQ-->>Order: PaymentFailedEvent
            Order->>Order: Save NeedsAttention and incident
            opt Unknown outcome
                Order->>MQ: payment.cancel
                MQ-->>Payment: Best-effort cancellation
                Payment->>Payment: Cancel or reconcile with provider
                Payment->>MQ: payment.cancelled
                MQ-->>Order: PaymentCancelledEvent
                alt Cancellation confirmed
                    Order->>MQ: inventory.release
                    MQ-->>Inventory: Release inventory
                    Inventory->>Inventory: Attempt to restore reserved stock
                    Inventory->>MQ: inventory.released
                    MQ-->>Order: InventoryReleasedEvent
                    Order->>Order: Save Cancelled or NeedsAttention
                else Cancellation not confirmed
                    Order->>Order: Remain in NeedsAttention
                end
            end
        end
    end
    loop Track order
        App->>Order: GET /orders
        Order-->>App: Current state and audit trail
        App-->>Customer: Show order status
    end
```

### Saga state machine

`InventoryReleased` is the current state name while the release command is
being processed; stock is confirmed released only when the corresponding
event succeeds. `NeedsAttention` may later be resolved by reconciliation or an
operator. `PaymentCompleted` exists in the enum but is not assigned by the
current state machine: a successful payment moves directly to `Completed`.

```mermaid
stateDiagram-v2
    [*] --> OrderCreated: Order accepted
    OrderCreated --> OrderCreated: Watchdog retries reservation
    OrderCreated --> InventoryReserved: InventoryReservedEvent
    OrderCreated --> Cancelled: InventoryReservationFailedEvent
    InventoryReserved --> Completed: PaymentCompletedEvent
    InventoryReserved --> InventoryReleased: PaymentFailedEvent - known transient failure
    InventoryReserved --> NeedsAttention: PaymentFailedEvent - unknown or permanent
    InventoryReserved --> InventoryReserved: Watchdog retries payment
    InventoryReleased --> Cancelled: InventoryReleasedEvent - success
    InventoryReleased --> NeedsAttention: InventoryReleasedEvent - failure
    InventoryReleased --> InventoryReleased: Watchdog retries release
    NeedsAttention --> InventoryReleased: PaymentCancelledEvent - confirmed
    NeedsAttention --> NeedsAttention: Cancellation not confirmed
    NeedsAttention --> Completed: Payment reconciled or operator resolution
    NeedsAttention --> Cancelled: Operator resolution
    NeedsAttention --> Inconsistent: Operator resolution
    OrderCreated --> NeedsAttention: Watchdog exhausted or lifetime expired
    InventoryReserved --> NeedsAttention: Watchdog exhausted or lifetime expired
    InventoryReleased --> NeedsAttention: Watchdog exhausted or lifetime expired
    Completed --> Inconsistent: Conflicting terminal event
    Cancelled --> Inconsistent: Conflicting terminal event
```

## Technology

| Area | Technology |
| --- | --- |
| Client | Flutter / Dart, `flutter_bloc`, HTTP |
| Backend APIs | ASP.NET Core on .NET 8 |
| Messaging | RabbitMQ |
| Persistence | SQLite with Entity Framework Core |
| Tests | Flutter widget tests, .NET xUnit end-to-end tests |
| Optional payment test integration | Stripe test mode |

## Run locally

### Prerequisites

- Flutter SDK and Dart
- .NET 8 SDK
- Docker Desktop with Docker Compose

### 1. Start RabbitMQ

From the repository root:

```powershell
docker compose -f backend\docker-compose.yml up -d
```

### 2. Start the backend services

Run each command in its own terminal from the repository root:

```powershell
dotnet run --no-launch-profile --project .\backend\src\auth_service\AuthService.csproj -- --urls http://localhost:5104
```

```powershell
dotnet run --no-launch-profile --project .\backend\src\inventory_service\InventoryService.csproj -- --urls http://localhost:5102
```

```powershell
dotnet run --no-launch-profile --project .\backend\src\payment_service\PaymentService.csproj -- --urls http://localhost:5103
```

```powershell
dotnet run --no-launch-profile --project .\backend\src\order_service\OrderService.csproj -- --urls http://localhost:5101
```

Start RabbitMQ before the three Saga services. The fake payment provider is
enabled by default, so no payment-provider secret is needed for local runs.

### 3. Start the Flutter app

In another terminal, from the repository root:

```powershell
cd frontend
flutter pub get
flutter run
```

The development API URLs default to `localhost`. This works for desktop and
web when the services run on the same machine. For the Android emulator, use
`10.0.2.2` instead of `localhost` in the client API base URLs; for a physical
device, use the development computer's LAN IP address.

Product images are loaded from Firebase Storage through InventoryService.
If the service or Firebase is unavailable, the app displays a placeholder.
Bucket configuration is documented in [backend/README.md](./backend/README.md).

The local demo account is documented in
[`backend/README.md`](./backend/README.md). It is for local evaluation only.

## Run tests

From the repository root, run the Flutter tests:

```powershell
cd frontend
flutter test
```

In another terminal at the repository root, run the backend tests:

```powershell
dotnet test backend/tests/donut_saga_tests/DonutSaga.Tests.csproj
```

The .NET tests exercise Saga success, stock and payment failures, compensation,
watchdog recovery, expired and duplicate commands, payment reconciliation, and
provider behavior without requiring a live payment account.

## Repository layout

```text
frontend/
  lib/                       Flutter application
  packages/                  Dart client/repository packages
  test/                      Flutter widget tests
  android/, ios/, ...        Platform projects
backend/
  DonutSaga.sln              .NET solution
  docker-compose.yml         Local RabbitMQ
  src/
    auth_service/            Local authentication API
    building_blocks/         Shared messaging and Saga contracts
    order_service/           Order orchestration and watchdog
    inventory_service/       Stock reservation and compensation
    payment_service/         Payment provider and reconciliation
  tests/donut_saga_tests/    .NET end-to-end and provider tests
  legacy/src/                Original starter service projects
```

## Configuration and operational endpoints

Each backend service has its own `appsettings.json` for RabbitMQ and Saga
settings. SQLite databases are created in the corresponding service directory
and are ignored by Git. Connection strings can be overridden with environment
variables; examples and supported names are in
[`backend/README.md`](./backend/README.md).

Useful local operator endpoints include:

- `GET /orders/operations/attention`
- `GET /orders/operations/inconsistent`
- `GET /orders/operations/incidents`
- `GET /orders/{orderId}/retries`
- `GET /payments/{idempotencyKey}`

## Limitations

- This is a demonstration of Saga and eventual consistency, not a production
  deployment blueprint.
- SQLite and the local RabbitMQ Compose setup are for development.
- The default payment provider is fake. Stripe must be explicitly configured
  with a test-mode secret; never commit secrets or use a live secret here.
- The sample authentication uses in-memory bearer-token state, so tokens are
  lost when AuthService restarts. Demo credentials and unrestricted local CORS
  are not suitable for production.
- The operator screens/endpoints are demonstration tooling and do not provide
  production-grade authorization, alert delivery, or incident management.
- The cart is local to the current app session; it is not persisted as a
  server-side cart.
