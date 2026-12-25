# Subscribely

A multi-tenant **subscription and billing system** for software sold as a service. It decides who pays, how much, when,
and what they can use, and keeps each customer's data in its own database.

[Architecture](#architecture) · [Design decisions](#design-decisions) · [When something fails](#when-something-fails) · [Run it locally](#running-locally)

## What it does

A customer is a company that signs up, picks a plan and invites its team. From there:

- **Free trial** of 14 days, with no card required and an email reminder three days before it ends.
- **Automatic billing** when the trial ends and at every renewal, monthly or yearly.
- **Exact plan changes:** an upgrade applies immediately and charges only the prorated difference; a downgrade waits until the end of the period.
- **Failed payments:** new attempts after 1, 3 and 7 days, then suspended access, and cancellation after 30 days. Customer data is never deleted.
- **Usage limits** on requests and users for each plan, with alerts at 80% and 100%.
- **Emails** for invitations, passwords, invoices and alerts, plus an **audit trail** of everything that changes.

![Overview of an account on the Pro plan, with its trial, monthly requests and seats](docs/screenshots/overview.png)

| Changing plans, with a preview of what happens | Using the demo product and watching the quota |
|---|---|
| ![Plan change screen](docs/screenshots/change-plan.png) | ![Playground with three projects](docs/screenshots/playground.png) |

## Architecture

A modular monolith in .NET 10. Each module is its own project and exposes only its contracts; architecture tests fail the
build when a module reaches into another.

```mermaid
flowchart LR
    Portal[Next.js portal] --> API[.NET 10 API]
    Client[Customer's system] -- API key --> API
    API --> Catalog[(Catalog database<br/>accounts, plans, invoices, outbox)]
    API --> Tenants[(One database<br/>per customer)]
    API -- usage counters --> Redis[(Redis)]
    Jobs[Hangfire jobs] --> Catalog
    Jobs -- charge --> Gateway[Payment gateway<br/>simulated]
    Gateway -- signed webhook --> API
```

What happens at a renewal:

```mermaid
flowchart LR
    A[Billing renews and<br/>issues the invoice] -- event --> B[Payments charges<br/>the card]
    B --> C[Gateway confirms<br/>by webhook]
    C --> D[Billing marks the<br/>invoice as paid]
    D -- event --> E[Notifications<br/>sends the receipt]
```

| Module | Responsibility |
|---|---|
| Tenancy | Sign-up, creation of the customer's database, users, sessions and API keys |
| Billing | Plans, subscriptions, proration and invoices |
| Payments | Cards, charges, retries and gateway webhooks |
| Metering | Monthly quota, counted in Redis with an atomic script |
| Notifications, Audit | Emails, and an append-only record of changes |
| Projects | A small demo product that consumes the quota |

## Design decisions

- **One database per customer.** A query that forgets a filter cannot return another customer's product data. The cost is
  running migrations on every database.
- **Events saved with the change (transactional outbox).** An invoice and the event that charges it are committed together,
  so neither exists without the other. Delivery can repeat, so every consumer is idempotent.
- **Charges carry an idempotency key.** A charge can be sent again after a crash or a timeout without charging twice.
- **Money is an integer in cents, and time is injected.** Tests move the clock through a 14-day trial and failed payments
  in seconds.

The full list, with the context and consequences of each one, is in the [architecture decisions](docs/architecture.md).

## When something fails

- **A module stops halfway:** events are saved in the same transaction as the change and delivered later. A failed delivery
  is retried after 10 seconds, 1, 5 and 30 minutes. After five attempts the message stays in `outbox.messages` and is
  logged as critical.
- **The payment gateway does not answer:** the result is unknown, so the invoice stays open and retries are scheduled. If
  the confirmation arrives later, it is accepted and the invoice is not charged again.
- **The process stops while charging:** a job that runs every 10 minutes resubmits the charge with the same idempotency key.
- **Redis is down:** product requests are allowed without counting, and the failure is logged. Availability was chosen over
  an exact quota.

## Running locally

All you need is [Docker Desktop](https://www.docker.com/products/docker-desktop/).

```bash
git clone https://github.com/rian-fuzinelli/Subscribely.git
cd Subscribely
cp .env.example .env
docker compose up -d --build
```

The first start takes a few minutes, because it builds the API and the portal. Then open **http://localhost:3000**.

| Address | What it is |
|---|---|
| http://localhost:3000 | Web portal (sign-up, subscription, invoices, usage) |
| http://localhost:8025 | Test inbox (Mailpit): invitations, invoices, alerts |
| http://localhost:8080/scalar | Interactive API documentation |
| http://localhost:8080/health/ready | API health |

To stop it, run `docker compose down` (keeps the data) or `docker compose down -v` (deletes everything).

> The values in `.env.example` are meant for your own machine. For any other environment, change the passwords and `JWT_SIGNING_KEY`.

## Try it in 5 minutes

The portal is in Portuguese, so the labels below appear as they do on screen.

1. At http://localhost:3000, click **Criar conta** (create account), choose a plan and fill in the details. The portal shows the account being prepared and lets you sign in within seconds.
2. Under **Assinatura → Meio de pagamento** (subscription → payment method), choose a test card. No real card data is used:

   | Test card | What happens to charges |
   |---|---|
   | Visa ending in 4242 | Approved |
   | Visa ending in 0002 | Declined (card declined) |
   | Mastercard ending in 9995 | Declined (insufficient funds) |
   | Mastercard ending in 3184 | First attempt declined, later ones approved |

3. Under **Mudar de plano** (change plan), preview what will happen before you confirm: a prorated charge now, or a change at the end of the period.
4. In the **Playground**, create projects in the demo product and watch the monthly quota go down with each action.
5. Under **Equipe** (team), invite someone and open the invitation email in Mailpit (http://localhost:8025).

Trial endings and renewals are handled by scheduled jobs that follow the real calendar. To see the whole cycle in
seconds (trial → invoice → failure → retries → suspension → reactivation), run the end-to-end tests below: they
control the clock.

## Running the tests

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), Docker running and, for the portal, [Node.js 22+](https://nodejs.org/).

```bash
dotnet test                                   # unit, architecture and integration tests
cd web && npm ci && npm test && npm run build # portal
```

There are more than 300 .NET tests. The integration tests start PostgreSQL, Redis and Mailpit in containers and follow whole
scenarios, such as trial → invoice → failed payment → suspension → reactivation, or one customer trying to read another's data.

## Structure

```
src/
  Subscribely.Api/      API: module composition, authentication, health checks
  BuildingBlocks/       shared code (money, results, database, outbox, jobs, audit)
  Modules/              Tenancy, Billing, Payments, Metering, Notifications, Audit, Projects
web/                    Next.js portal (details in web/README.md)
tests/                  unit, architecture and integration tests
specs/                  specification of each module, written before the code
docs/                   architecture decisions
```

The [module specs](specs/OVERVIEW.md) are in Portuguese.

## Scope

- The payment gateway is simulated. A real one, such as Stripe, means implementing `IPaymentGateway`.
- Amounts are in Brazilian reais (BRL) only, and the portal is in Portuguese.
- All customer databases live on the same PostgreSQL server.

## License

[MIT](LICENSE)
