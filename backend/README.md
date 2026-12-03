# Local backend

The runnable saga services are in `backend/src`. Start each service in a
separate terminal from the repository root:

```powershell
dotnet run --project backend/src/inventory_service/InventoryService.csproj -- --urls http://localhost:5102
dotnet run --project backend/src/payment_service/PaymentService.csproj -- --urls http://localhost:5103
dotnet run --project backend/src/order_service/OrderService.csproj -- --urls http://localhost:5101
```

They listen on ports 5102, 5103, and 5101 respectively. Start Inventory and
Payment before submitting an order to Order. The separate `src/` projects are
the untouched ASP.NET starter templates and do not expose the saga endpoints.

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

AuthService creates a demo account on first startup if it does not already
exist:

- Email: `demo@donuts.app`
- Password: `Demo123!`

This account is for local evaluation only. User records and order saga state
survive service restarts; bearer tokens remain in memory and must be obtained
again by signing in. SQLite keeps local setup simple. Switching to PostgreSQL
later requires adding its EF Core provider and configuring the provider and
database connection for each service.
