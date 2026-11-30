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
