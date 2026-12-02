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

AuthService and OrderService use separate SQLite databases (`auth.db` and
`orders.db`) in their respective project directories. Their schemas are created
at startup. Override the database locations with `ConnectionStrings__Auth` or
`ConnectionStrings__Orders` when needed. These local database files are ignored
by Git.

AuthService creates a demo account on first startup if it does not already
exist:

- Email: `demo@donuts.app`
- Password: `Demo123!`

This account is for local evaluation only. User records and order saga state
survive service restarts; bearer tokens remain in memory and must be obtained
again by signing in. SQLite keeps local setup simple. Switching to PostgreSQL
later requires adding its EF Core provider and configuring the provider and
database connection for each service.
