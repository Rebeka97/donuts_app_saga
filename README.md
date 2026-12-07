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

## Documentation and setup

- [Frontend: prerequisites, running and tests](./frontend/README.md)
- [Backend: Docker, architecture, Saga diagrams and operations](./backend/README.md)

## Repository layout

- `frontend/` - Flutter app, packages and platform projects.
- `backend/` - services, tests and Docker Compose configuration.

This project is a local demo, not a production payment or authentication system.
