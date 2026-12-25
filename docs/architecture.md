# Architecture decisions

Format: **Context → Decision → Consequences**. All of them are **Accepted**.

## ADR-001: Modular monolith with vertical slices

- **Context:** the domain has clear boundaries (identity, billing, payments, usage, notifications, audit), but the team is small and microservices would add operational cost with no benefit.
- **Decision:** one project per module, with everything `internal` except `Contracts` (interfaces and events). Each feature is a slice (endpoint + handler) inside its module.
- **Consequences:** the compiler and the architecture tests (NetArchTest) enforce the boundaries. Modules talk only through synchronous contracts or events. Extracting a service later means moving one project.

## ADR-002: One database per tenant, plus a Catalog database

- **Context:** leaking data between customers is the most serious failure a SaaS can have.
- **Decision:** each tenant has its own database (`subscribely_t_{slug}`) on the same PostgreSQL instance, created automatically at sign-up. A **Catalog** database holds the control plane (tenants, users, plans, subscriptions, invoices, payments, outbox, audit).
- **Consequences:** product data is physically isolated, while billing and sign-in query a single database. Connections come from a template in `appsettings`, with no per-tenant password in a file. EF global filters reinforce the isolation in the Catalog.

## ADR-003: Own JWT with rotating refresh tokens, and API keys for the product

- **Context:** users manage the account, while the customer's systems consume the product under a quota.
- **Decision:** a 15-minute JWT access token plus a rotating refresh token with **reuse detection per family**. Product endpoints accept an API key (`sk_live_…`, stored as SHA-256 and shown once) or a TenantAdmin session (the portal playground).
- **Consequences:** self-contained, with no external identity provider. Access is role-based, with `PlatformAdmin`, `TenantAdmin` and `Member`. A resource that belongs to another tenant returns **404**, so its existence is not revealed.

## ADR-004: Transactional outbox and Hangfire

- **Context:** state changes must trigger effects (provision a database, send an email, charge a customer) without losing events when something fails.
- **Decision:** events are written to `outbox.messages` **in the same transaction** as the change, and a dispatcher delivers them to the consumers. Heavy or scheduled work runs in Hangfire, stored in PostgreSQL.
- **Consequences:** delivery is at least once, so every consumer and job is idempotent. Failed messages are retried with increasing delays (10 s, 1, 5 and 30 min), so a short outage does not exhaust the five attempts; an exhausted message is logged as critical and needs manual action. Migrations and the Hangfire schema run under an advisory lock, which is safe with several replicas.

## ADR-005: Fake payment gateway with signed webhooks

- **Context:** real gateways require an account and tie the tests to external services.
- **Decision:** an `IPaymentGateway` abstraction with a fake provider, called over HTTP with retries and idempotency, that sends **real HTTP** webhooks signed with HMAC-SHA256. They are received insert-first, with a unique key per event.
- **Consequences:** idempotency, ordering and signatures can be tested locally. A timeout means the outcome is unknown: a success that arrives later still settles the invoice, and a charge left without an answer is resubmitted with the same idempotency key. Switching to Stripe means implementing the interface.

## ADR-006: Money in cents and injected time

- **Context:** proration and billing cycles tolerate neither rounding errors nor tests that depend on the clock.
- **Decision:** amounts are `long` values (cents, BRL) with explicit half-up rounding, and all code uses `TimeProvider`.
- **Consequences:** calculations are exact, and tests move time forward with `FakeTimeProvider` (14-day trial, payment retries on days 1, 3 and 7).

## ADR-007: Append-only audit in the same transaction

- **Context:** billing and security need to know who did what, when and from where.
- **Decision:** an EF interceptor records changes to `[Auditable]` entities and explicit actions in the same transaction. Sensitive fields are marked `[NotAudited]`. A trigger and `REVOKE` prevent `UPDATE` and `DELETE`.
- **Consequences:** nothing changes without a trail. An architecture test requires `[NotAudited]` on hash, token and secret fields.

## ADR-008: Spec-driven development

- **Context:** the project is built with AI support, and code without a specification tends to drift.
- **Decision:** each module has `spec.md` → `plan.md` → `tasks.md` in [`specs/`](../specs/). One task is one commit.
- **Consequences:** decisions can be traced back to the spec, and progress is recorded in [`specs/PROGRESS.md`](../specs/PROGRESS.md).

## ADR-009: Web portal as a BFF

- **Context:** the portal needs the authenticated API without exposing tokens to browser scripts.
- **Decision:** Next.js with Server Components and Server Actions. The JWT and the refresh token stay in `HttpOnly` cookies, and only the portal server talks to the API. The code is organised in vertical slices (`web/src/features/<slice>`).
- **Consequences:** no token reaches the browser's JavaScript. Each screen has its own slice with data, actions and components.
