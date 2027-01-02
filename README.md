# Nakshatra

[![Sponsor](https://img.shields.io/badge/Sponsor-charles2ke-ea4aaa?logo=githubsponsors)](https://github.com/sponsors/charles2ke)

Nakshatra is an online shopping platform: a .NET 11 microservice backend behind a single API
gateway, plus a React + TypeScript portal for customers, vendors, admins and fulfillment agents.

🌐 **Live portal: https://charles2ke.github.io/Nakshatra/** — the React portal published to
GitHub Pages by [`.github/workflows/pages.yml`](.github/workflows/pages.yml). It is the frontend
only, so it runs in **demo mode**: sample products, users and orders are served from the
browser and changes are kept in local storage. Set the `VITE_API_BASE_URL` repository variable
to a reachable gateway for live data.

📐 **[Architecture & system design](docs/architecture.md)** — diagrams, service catalog, event
flows and design trade-offs.

![The Nakshatra portal home page](frontend/e2e/screenshots/home-page.png)

**Contents:** [Quick start](#quick-start) · [At a glance](#at-a-glance) ·
[Repository layout](#repository-layout) · [What each persona can do](#what-each-persona-can-do) ·
[Run the full stack](#run-the-full-stack) · [Run pieces individually](#run-pieces-individually) ·
[Tests and linting](#tests-and-linting) · [Configuration](#configuration) ·
[External integrations](#external-integrations) · [Troubleshooting](#troubleshooting) ·
[Deploying to Kubernetes](#deploying-to-kubernetes) ·
[Deploying the portal to GitHub Pages](#deploying-the-portal-to-github-pages)

## Quick start

| I want to… | Run this | Then open |
|------------|----------|-----------|
| See the portal only (no backend) | `cd frontend && npm install && npm run dev` | http://localhost:5173 |
| Run everything (services, Mongo, Redis, Kafka) | `docker compose up --build` | http://localhost:8080 |
| Hack on one service | `dotnet run --project backend/src/Nakshatra.Catalog.Service` | http://localhost:5003 |

The portal ships with a persona switcher in the header — pick a user to see the navigation and
pages available to customers, vendors, admins or fulfillment agents.

## At a glance

```mermaid
flowchart LR
    U([Customers, vendors,<br/>admins, agents]) --> P[React portal]
    P -->|/api/*| G[API gateway<br/>YARP]
    G --> S[15 domain services<br/>catalog, search, cart, order,<br/>payment, billing, fulfillment,<br/>inventory, supply chain, media,<br/>recommendation, notification,<br/>user, vendor, analytics]
    S --> M[(MongoDB)]
    S --> R[(Redis)]
    S <--> K[(Kafka)]
```

- **Synchronous reads** go through the gateway to the owning service; services call each other
  over HTTP only for reads (for example search and cart read the catalog).
- **Writes are integrated asynchronously**: orders, payments, inventory, supply-chain and media
  events flow over Kafka, so fulfillment, billing, notifications and recommendations react
  without coupling to the producer.
- **Mongo, Redis and Kafka are optional in development** — services fall back to in-process
  implementations when they are not configured, so anything runs standalone.

## Repository layout

| Path | Contents |
|------|----------|
| `backend/src/Nakshatra.Gateway` | YARP reverse proxy, the only entry point for `/api/*` |
| `backend/src/Nakshatra.*.Service` | The 15 domain microservices (ASP.NET Core minimal APIs) |
| `backend/src/Nakshatra.Shared` | Shared models, storage, caching, messaging and `ServiceDefaults` |
| `backend/tests/Nakshatra.Tests` | Unit and endpoint tests |
| `frontend/` | React + Vite portal, i18n (bn/de/en/es/fr/ga/hi/it/zh) and Playwright e2e tests |
| `infra/k8s/` | Kubernetes manifests (namespace, config, one per service, portal + ingress) |
| `docs/architecture.md` | Architecture and system design documentation |
| `docker-compose.yml` | Full local stack: Mongo, Redis, Kafka, all services and the portal |

## What each persona can do

The portal keeps one navigation shell and swaps the visible pages per persona
(`frontend/src/components/Layout.tsx` route guards):

| Persona | Pages available |
|---------|-----------------|
| **Customer** | Home, My Profile, Search, Cart, Wish List, Checkout, Orders, Addresses, Billing, Notifications |
| **Vendor** | Home, My Profile, Orders, Billing, Inventory & demand planning, Products setup, Notifications |
| **Admin** | Everything, including vendor, user and coupon setup |
| **FulfillmentAgent** | Home, My Profile, Orders, Fulfillment board (shipments and incoming returns), Notifications |

Selecting a user from the header switcher stores the persona locally; picking *Sign out* clears it.
Restricted routes render an "access restricted" message instead of failing.
*My Profile* (`/profile`) shows the signed-in user's details and groups every section their persona can reach
(shopping, orders & payments, account, selling, operations, administration).

Customers can cancel their own orders, and admins any order, until it ships. Cancelling returns the
reserved stock, refunds a captured payment and stops the shipment. Checkout reports stock-outs
before payment is taken, and the header shows the cart size and the number of unread notifications.
The payment service also periodically reconciles captured payments against cancelled or returned orders,
so captures recorded after cancellation and transient refund failures are retried. Refunds require the
original provider to remain configured; unresolved provider outcomes may require manual reconciliation.
Refund completion events are acknowledged durably and retried after publication failures without
refunding again; downstream consumers must tolerate duplicate completion events.

The shopping experience follows the familiar large-marketplace patterns:

- **Discovery** — a deals strip (list price vs. price), recently viewed products and *Inspired by
  your browsing history* picks on the home page, star ratings on product cards, and search
  refinements for category, minimum rating, in-stock only, deals only and sort order (price,
  rating, newest). Each refinement shows how many results it would return, and the active filters
  appear as chips that remove one filter at a time (or all at once). Product cards open a *Quick
  view* dialog and can be added to a side-by-side comparison of up to four products, which marks
  the lowest price and the top rating.
- **Product page** — reviews marked *Verified Purchase* (with a verified-only filter) and helpful
  votes (the page remembers which reviews the shopper has already voted on), customer questions
  and answers, *Frequently bought together* (pick the products and add them all in one step;
  sold-out products are left out), *Notify me when available* for sold-out products, *Add to Wish
  List* and *Buy Now* (checks out the single product without touching the cart). A review posted
  while the order service is unreachable is checked again in the background and gets the badge
  once the purchase is confirmed.
- **Cart and checkout** — adding a product opens a slide-out mini-cart that shows how far the cart
  is from free shipping (the cart page shows the same progress bar), *Save for later*, a wish list
  (*Move to cart* refuses sold-out products; when a saved product's price drops below its price
  when added, the shopper gets a notification, also sent by email when SMTP is configured), an
  address book with a default address, coupon codes,
  Standard / Expedited / One-Day delivery with an estimated delivery date, free standard shipping
  above a threshold, and gift wrap with a gift message. Each line keeps its product's currency; at
  checkout the shopper picks one currency, and prices, fees and fixed coupons are converted to it
  before payment. The built-in exchange rates are illustrative (`Currency:Rates:<CODE>` overrides
  them, in units per US dollar).
- **Tax and invoices** — checkout and invoices itemise tax for the destination (US state sales tax,
  VAT, Indian GST, Canadian GST/HST/PST). The built-in rates are simplified and are not tax advice:
  check them, and override them with `Tax:Rates:<COUNTRY>[-REGION]`, before real sales. Rates are
  fractions from `0` to `1`, such as `0.19` for 19%.
- **Gift cards** — buy one, look up its balance, pay all or part of an order with it, and get
  refunds back on it. The browser keeps a recovery capability until the buyer confirms saving the code;
  keep browser data and retry an unresolved purchase with the original payment details rather than buying again.
  Purchases started in separate tabs retain separate recovery records. Review another pending purchase
  to move past an unresolved one; acknowledging a code removes only that purchase's record.
  Treat browser storage as sensitive: anyone with access to it can recover the card. Demo mode is not
  suitable for real funds.
  API clients must supply a fresh cryptographically random 32-byte lowercase hex `purchaseKey` for each
  purchase and retain it securely until delivery. Retries must use the same key and purchase parameters;
  `recoverOnly: true` recovers a captured purchase without charging. The payment service stores only a hash
  of the capability, not the code or card credentials. Only token-only requests to a provider with an
  explicit replay guarantee can be sent again
  after an unknown outcome; attempts using raw card details or no token require manual reconciliation
  if their result is unknown. A crash before sending such an attempt also requires reconciliation.
  Legacy pending purchase intents require manual reconciliation. Pending ambiguous Stripe charges older than 23 hours
  require manual reconciliation instead of automatic retry, because provider idempotency records can expire;
  cached provider errors can also require reconciliation before that deadline.
  Durable recovery requires MongoDB; the in-memory store is lost on restart. The current API has no
  purchaser authentication, so possession of the capability is sufficient for recovery.
- **Subscriptions** — subscribe to a product at a discount, with automatic orders and billing;
  pause, resume or cancel at any time. A declined card pauses the subscription and notifies the
  shopper. Card saving works with the simulated gateway only: with Stripe it is refused, because
  the portal does not tokenise cards.
- **Checkout reminders** — a shopper who leaves checkout gets one email (when SMTP is configured)
  or in-app notification with a link back (after `CheckoutRecovery:DelayMinutes`, 60 by default;
  set `Portal:BaseUrl` to the portal's address). Nothing is sent once the order is paid.
- **Analytics** — admins and vendors see sales, conversion, return rate and top products. The
  service counts only events it has received, so earlier orders are missing, and like the rest of
  the API it does not authenticate callers. Legacy cart events without an occurrence timestamp
  are omitted because their activity date cannot be recovered.
- **After purchase** — order search and status/time filters, estimated delivery on each order,
  *Buy it again*, and returns within 30 days of delivery: the fulfillment agent receives the
  return, which restocks the items and refunds the payment.
- **Dark mode** — the portal follows the device's light or dark setting until the shopper picks a
  theme with the header toggle; the choice is remembered in the browser.

Destructive actions — removing an address or a wish-list item, deleting a coupon or a product —
ask for an inline confirmation first.

## Run the full stack

```bash
docker compose up --build
```

- Portal: http://localhost:8080
- Gateway: http://localhost:5000 (health check at `/health`)

## Run pieces individually

Prerequisites: the .NET 11 SDK and Node.js 26, the versions the Docker images and the Pages
workflow build with.

Backend (any service; the gateway expects services on ports 5001–5015):

```bash
dotnet build backend/Nakshatra.slnx
dotnet run --project backend/src/Nakshatra.Gateway
dotnet run --project backend/src/Nakshatra.Catalog.Service
```

For analytics started without its launch profile, set its URL to `http://localhost:5015`
to match the local gateway; containers configure port 8080 instead.

Frontend (see [`frontend/README.md`](frontend/README.md) for details, including how to add a
locale):

```bash
cd frontend
npm install
npm run dev        # http://localhost:5173
```

`VITE_API_BASE_URL` points the portal at the gateway (default `http://localhost:5000`).

## Tests and linting

```bash
dotnet test backend/Nakshatra.slnx        # backend unit + endpoint tests

cd frontend
npm run lint                              # oxlint
npm run build                             # type-check + production build
npx playwright install --with-deps chromium
npm run test:e2e                          # Playwright e2e, screenshots in e2e/screenshots
```

The backend tests use xUnit v3 through the `xunit.v3.mtp-off` package, which keeps them on the
VSTest runner that `dotnet test` uses by default.

## Configuration

Every service reads configuration from `appsettings.json` and environment variables:

| Setting | Purpose |
|---------|---------|
| `Mongo__ConnectionString`, `Mongo__Database` | Document store; omitted ⇒ in-memory repository |
| `Redis__ConnectionString` | Cache; omitted ⇒ in-memory cache |
| `Kafka__BootstrapServers` | Event bus; omitted ⇒ in-process event bus |
| `Cors__AllowedOrigins__N` | Origins allowed to call the API |
| `RateLimit__PermitsPerMinute` | Per-IP, per-replica request limit (default 600) |
| `ReverseProxy__Clusters__*` | Gateway routing targets |
| `Payments__Provider`, `Payments__Stripe__SecretKey` | Stripe integration; omitted ⇒ simulated gateway |
| `Notifications__Smtp__*` | SMTP email delivery; omitted ⇒ in-app feed only |
| `Notifications__Twilio__*` | Twilio SMS delivery; omitted ⇒ in-app feed only |
| `Notifications__Webhook__Url`, `__Token` | Outbound webhook delivery; omitted ⇒ in-app feed only |

Address books migrate lazily from the legacy `addresses` collection into one
`addressbookdocuments` document per user. If legacy data has multiple defaults, the newest
default is kept; if it has none, the newest address becomes the default. The new document is
authoritative even when empty, and legacy documents are retained. Stop all old user-service
instances before deploying this change: old instances still write the legacy collection, and
rolling back requires explicitly migrating the new documents back. MongoDB writes use majority
acknowledgement; the in-memory fallback is shared only within one process. MongoDB's 16 MiB
document limit applies to each address book.

Several tests (address books, cart and wish-list moves, wish-list price alerts, reviews and
answers, stock alerts and rating aggregates) also have MongoDB variants. They are skipped unless
`NAKSHATRA_TEST_MONGO` is set to a MongoDB connection string when you run `dotnet test`.

## External integrations

Third-party providers sit behind interfaces and are enabled by configuration, so the stack still
runs end to end without any external accounts:

| Integration | Service | Enable with | Without it |
|-------------|---------|-------------|------------|
| Stripe (PaymentIntents, refunds) | Payment | `PAYMENTS_PROVIDER=stripe STRIPE_SECRET_KEY=sk_... docker compose up` | Simulated card gateway |
| SMTP email | Notification | `SMTP_HOST`, `SMTP_PORT`, `SMTP_USERNAME`, `SMTP_PASSWORD`, `SMTP_FROM_ADDRESS` | Notification stays in the in-app feed |
| Twilio SMS | Notification | `TWILIO_ACCOUNT_SID`, `TWILIO_AUTH_TOKEN`, `TWILIO_FROM_NUMBER` | Notification stays in the in-app feed |
| Outbound webhook | Notification | `NOTIFICATIONS_WEBHOOK_URL`, `NOTIFICATIONS_WEBHOOK_TOKEN` | Notification stays in the in-app feed |

With Stripe enabled the portal must tokenize the card with Stripe.js and send the resulting token
as `paymentMethodToken`; requests that still contain a card number are rejected so raw card data
never reaches the backend. See [`docs/architecture.md`](docs/architecture.md) for the full
integration design.

## Troubleshooting

| Symptom | Likely cause and fix |
|---------|----------------------|
| Portal loads but every list is empty | The gateway is not reachable. Check `VITE_API_BASE_URL` (default `http://localhost:5000`) and `curl http://localhost:5000/health`. |
| Navigation only shows *Home* | No user is selected — pick one from the persona switcher in the header. |
| A page says "access restricted" | The selected persona is not allowed on that route; switch to a persona from the table above. |
| `docker compose up` fails on Kafka or Mongo | Ports 9092/27017/6379 are already in use locally, or the machine is low on memory. Stop the conflicting services or run individual projects instead — Mongo, Redis and Kafka are optional. |
| `mongo` keeps restarting after pulling a newer version | The `mongo-data` volume was written by MongoDB 7, which MongoDB 9 cannot open. Run `docker compose down -v` to recreate the volumes — this deletes all local data, including uploaded media — or upgrade the data through MongoDB 8 first. Recreate the volumes the same way if Kafka fails to start with a `kafka-data` volume left by the old Bitnami image. |
| Playwright fails with "browser not installed" | Run `npx playwright install --with-deps chromium` in `frontend/`. |
| Locale shows English text after switching | The key is missing from that catalog; the app falls back to `en` and logs a one-time `console.warn` with the key name. |

## Deploying to Kubernetes

```bash
kubectl apply -f infra/k8s/
```

Manifests create the `nakshatra` namespace, a ConfigMap with all routing and backing-store
addresses, a Deployment plus ClusterIP Service per microservice, and the portal behind an
Ingress. Replace the placeholder Secret with a real secret store before any non-local use.

## Deploying the portal to GitHub Pages

Every push to `main` builds the portal and publishes it to
https://charles2ke.github.io/Nakshatra/.

- Set **Settings → Pages → Source** to **GitHub Actions**. `GITHUB_TOKEN` cannot change that
  setting, so the workflow only checks it and logs a warning while it is still **Deploy from a
  branch**. In that mode GitHub's own *pages build and deployment* run publishes a
  Jekyll-rendered `README.md` on every push to `main`; the workflow redeploys the portal when
  that run completes, so the README is live only until the redeploy finishes.
- `BASE_PATH` sets the Vite base so assets and routes resolve under `/Nakshatra/`.
- `index.html` is copied to `404.html` so client-side routes survive a reload.
- Set the `VITE_API_BASE_URL` repository variable to point the published portal at a
  publicly reachable gateway. Without it the build sets `VITE_DEMO_MODE=true`, so the portal
  answers every API call in the browser from sample data (`frontend/src/api/demo.ts`) and shows
  a demo banner with a **Reset demo data** button.
