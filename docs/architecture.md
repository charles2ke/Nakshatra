# Nakshatra — Architecture & System Design

Nakshatra is an online shopping platform built as a set of small .NET 11 microservices behind a
single API gateway, with a React single-page portal as the only user-facing client. Services
communicate synchronously over HTTP for reads and asynchronously over Kafka for domain events.

- [1. Goals and constraints](#1-goals-and-constraints)
- [2. System context](#2-system-context)
- [3. Container / service map](#3-container--service-map)
- [4. Service catalog](#4-service-catalog)
- [5. Event-driven design](#5-event-driven-design)
- [6. Key flows](#6-key-flows)
- [7. Data design](#7-data-design)
- [8. Cross-cutting concerns](#8-cross-cutting-concerns)
- [9. Deployment topology](#9-deployment-topology)
- [10. External integrations](#10-external-integrations)
- [11. Design decisions and trade-offs](#11-design-decisions-and-trade-offs)

---

## 1. Goals and constraints

| Goal | How it is met |
|------|---------------|
| Independent deployability | Each service is its own ASP.NET Core minimal-API process, built into its own image from the shared `backend/Dockerfile`. |
| One entry point for the portal | `Nakshatra.Gateway` (YARP reverse proxy) exposes every `/api/*` route; the portal never calls a service directly. |
| Loose coupling on the write path | State changes are published as Kafka events; downstream services react without the producer knowing about them. |
| Runs anywhere, including a laptop | Mongo, Redis and Kafka are optional — when unconfigured, `ServiceDefaults` substitutes in-process implementations so every service still starts and serves traffic. |
| Horizontal scalability | Services are stateless; all state lives in MongoDB, Redis, Kafka or the media volume, so replicas can be added or removed freely. |

## 2. System context

```mermaid
flowchart LR
    Customer([Customer])
    Vendor([Vendor])
    Admin([Admin])
    Agent([Fulfillment agent])

    subgraph Nakshatra
        Portal[React portal<br/>Vite + TypeScript]
        Gateway[API gateway<br/>YARP]
        Services[15 domain microservices]
    end

    Mongo[(MongoDB<br/>documents)]
    Redis[(Redis<br/>cache)]
    Kafka[(Kafka<br/>event log)]
    Files[(Media volume<br/>originals + renditions)]
    PSP[[Stripe<br/>payments]]
    Comms[[SMTP / Twilio / webhooks<br/>notification delivery]]

    Customer --> Portal
    Vendor --> Portal
    Admin --> Portal
    Agent --> Portal
    Portal -->|/api/*| Gateway
    Gateway --> Services
    Services --> Mongo
    Services --> Redis
    Services <--> Kafka
    Services --> Files
    Services --> PSP
```

The four personas (`Customer`, `Vendor`, `Admin`, `FulfillmentAgent`) are modelled in
`Nakshatra.Shared.Models.Persona` and drive the portal's navigation and route guards.

## 3. Container / service map

```mermaid
flowchart TB
    Portal[Portal<br/>nginx :8080]
    GW[Gateway :5000]
    Portal --> GW

    subgraph Identity[Identity]
        USER[User :5001]
        VENDOR[Vendor :5002]
    end

    subgraph Discovery[Browse and discovery]
        CATALOG[Catalog :5003]
        SEARCH[Search :5004]
        REC[Recommendation :5006]
        MEDIA[Media :5011]
    end

    subgraph Buying[Buying]
        CART[Cart :5005]
        ORDER[Order :5007]
        PAY[Payment :5009]
        BILL[Billing :5010]
    end

    subgraph Supply[Supply and delivery]
        INV[Inventory :5012]
        FUL[Fulfillment :5008]
        SC[SupplyChain :5013]
    end

    NOTIF[Notification :5014]
    ANALYTICS[Analytics :5015]

    GW --> USER
    GW --> VENDOR
    GW --> CATALOG
    GW --> SEARCH
    GW --> REC
    GW --> MEDIA
    GW --> CART
    GW --> ORDER
    GW --> PAY
    GW --> BILL
    GW --> INV
    GW --> FUL
    GW --> SC
    GW --> NOTIF
    GW --> ANALYTICS

    SEARCH -->|HTTP| CATALOG
    CART -->|HTTP| CATALOG
    ORDER -->|HTTP| CATALOG
    REC -->|HTTP| CATALOG

    ORDER -. publish/subscribe .-> KAFKA[(Kafka)]
    PAY -. publish .-> KAFKA
    INV -. publish/subscribe .-> KAFKA
    MEDIA -. publish/subscribe .-> KAFKA
    SC -. publish/subscribe .-> KAFKA
    KAFKA -. subscribe .-> FUL
    KAFKA -. subscribe .-> BILL
    KAFKA -. subscribe .-> REC
    KAFKA -. subscribe .-> NOTIF
```

Ports shown are the local development ports (`launchSettings.json`, and the gateway's
`ReverseProxy` cluster addresses). In Docker Compose and Kubernetes every service listens on
`8080` and is addressed by DNS name.

## 4. Service catalog

| Service | Responsibility | Key endpoints | Publishes | Consumes |
|---------|----------------|---------------|-----------|----------|
| **Gateway** | Single ingress, CORS, `/api/*` routing to the owning service | `/health`, `/api/**` | — | — |
| **User** | Users and personas; per-user address books with one default address | `/api/users`, `/api/personas`, `/api/users/by-persona/{persona}`, `/api/users/{userId}/addresses` (`/{addressId}`, `/{addressId}/default`) | — | — |
| **Vendor** | Vendor master data | `/api/vendors` | — | — |
| **Catalog** | Product master data (list price for deals, rating aggregates), stock reservation and release, reviews (verified purchase checked against the order service, and re-checked in the background when it could not be reached; helpful votes, with `?userId=` reporting whether that shopper already voted), customer questions and answers, back-in-stock alerts, price-drop announcements | `/api/products`, `/api/products/{id}/reserve`, `/api/products/{id}/release`, `/api/products/categories`, `/api/products/{id}/reviews`, `.../reviews/{reviewId}/helpful`, `/api/products/{id}/questions`, `.../questions/{questionId}/answers`, `/api/products/{id}/stock-alerts` | `products.back-in-stock`, `products.price-dropped` | — |
| **Search** | Keyword search, filtering (including category, minimum rating, in stock and deals), result counts per refinement (facets), sorting (relevance, price, rating, newest), paging and type-ahead over catalog data | `/api/search`, `/api/search/suggest` | — | — |
| **Cart** | Per-user cart lines (each priced in its product's currency; the cart has a currency only while every line shares one), all-or-nothing bundle adds, saved-for-later lines and wish lists (moving a sold-out product to the cart is refused with `409`; a lower price than when a product was saved alerts the shopper); ordered lines are removed once the order is placed, except for Buy Now orders, which never came from the cart; one reminder for each abandoned checkout | `/api/cart/{userId}` and item add/update/remove, `.../items/bulk`, `.../items/{productId}/save-for-later`, `.../saved/{productId}/move-to-cart`, `/api/cart/{userId}/checkout`, `/api/wishlist/{userId}` | `cart.item-added`, `wishlist.price-dropped`, `checkout.abandoned` | `orders.created`, `orders.status-changed`, `products.price-dropped` |
| **Recommendation** | Co-purchase graph, "also purchased", basket recommendations, picks inspired by recently viewed products | `/api/recommendations/also-purchased/{productId}`, `/api/recommendations/basket`, `/api/recommendations/for-you` | — | `orders.created` |
| **Order** | Order creation with all-or-nothing stock reservation, pricing in the currency every line shares or converted to a chosen one (coupon discount, delivery fee, gift wrap and itemised regional tax), subscriptions, delivery speeds with estimated delivery dates, coupons, status transitions, cancellation (releases stock until the order ships), returns within 30 days of delivery | `/api/orders`, `/api/orders/quote`, `/api/orders/shipping-policy`, `/api/orders/{id}/status`, `/api/orders/{id}/cancel`, `/api/orders/{id}/return`, `/api/orders/{id}/return/complete`, `/api/orders/currencies`, `/api/subscriptions`, `/api/coupons` | `orders.created`, `orders.status-changed`, `subscriptions.payment-due`, `subscriptions.paused` | `payments.completed` |
| **Payment** | Authorization and refunds through Stripe, or a simulated gateway when no provider is configured; payments are checked against the order, and captured payments are refunded when an order is cancelled or returned; gift cards with a ledger | `/api/payments`, `/api/payments/{id}/refund`, `/api/payments/methods`, `/api/gift-cards`, `/api/gift-cards/balance` | `payments.completed` | `orders.status-changed`, `subscriptions.payment-due` |
| **Billing** | Invoices derived from orders and payments, with discount, shipping, gift-wrap and itemised tax lines | `/api/billing/invoices` | — | `orders.created`, `payments.completed` |
| **Fulfillment** | Shipments and their stage transitions; only paid, non-cancelled orders advance | `/api/fulfillment/shipments`, `.../advance` | — | `orders.created`, `orders.status-changed` |
| **Inventory** | Stock levels, adjustments, replenishment, demand forecasting, reorder suggestions; a sale is reversed when its order is cancelled before shipping or returned | `/api/inventory`, `.../adjust`, `.../replenish`, `.../forecast`, `/api/inventory/reorder-suggestions` | `inventory.adjusted`, `inventory.low`, `inventory.replenishment-ordered` | `orders.created`, `orders.status-changed` |
| **SupplyChain** | End-to-end traceability of orders (including return stages) and replenishments | `/api/supplychain/traces`, `/api/supplychain/stages` | `supplychain.event-recorded` | `orders.created`, `orders.status-changed`, `inventory.replenishment-ordered` |
| **Media** | Uploads, sandboxed storage, background transcoding into renditions | `/api/media`, `/api/media/{id}/renditions/{rendition}` | `media.uploaded`, `media.transcoded` | `media.uploaded` |
| **Notification** | Per-user notification inbox fed by domain events, delivered over email/SMS/webhooks | `/api/notifications`, `.../read`, `.../read-all` | — | `orders.created`, `orders.status-changed`, `payments.completed`, `supplychain.event-recorded`, `inventory.low`, `inventory.replenishment-ordered`, `media.transcoded`, `products.back-in-stock`, `wishlist.price-dropped`, `checkout.abandoned`, `subscriptions.paused` |
| **Analytics** | Sales, conversion, return rate and top products per currency, for all vendors or one, built only from events | `/api/analytics/report` | — | `orders.created`, `orders.status-changed`, `cart.item-added` |

Legacy cart and saved-for-later lines without a currency are backfilled from Catalog on cart reads,
without changing their stored prices. This assumes the product's currency has not changed since the
line was saved; legacy lines do not record its original currency. If a lookup fails, the currency remains unknown and the portal
does not show a subtotal or allow checkout until all active line currencies are known. Historical
order snapshots are not backfilled.

## 5. Event-driven design

Topic names are centralized in `Nakshatra.Shared.Messaging.Topics`. Every message is wrapped in an
`EventEnvelope(Topic, Key, Payload)` where the key is the aggregate id (order id, product id, …),
so Kafka partitioning preserves per-aggregate ordering.

```mermaid
flowchart LR
    ORDER[Order] -->|orders.created| FUL[Fulfillment]
    ORDER -->|orders.created| BILL[Billing]
    ORDER -->|orders.created| INV[Inventory]
    ORDER -->|orders.created| REC[Recommendation]
    ORDER -->|orders.created| SC[SupplyChain]
    ORDER -->|orders.created| NOTIF[Notification]
    ORDER -->|orders.created| CART[Cart]
    ORDER -->|orders.status-changed| SC
    ORDER -->|orders.status-changed| NOTIF
    ORDER -->|orders.status-changed| FUL
    ORDER -->|orders.status-changed| INV
    ORDER -->|orders.status-changed| PAY[Payment]

    PAY[Payment] -->|payments.completed| ORDER
    PAY -->|payments.completed| BILL
    PAY -->|payments.completed| NOTIF

    INV -->|inventory.low| NOTIF
    INV -->|inventory.replenishment-ordered| SC
    INV -->|inventory.replenishment-ordered| NOTIF

    SC -->|supplychain.event-recorded| NOTIF

    CAT[Catalog] -->|products.back-in-stock| NOTIF
    CAT -->|products.price-dropped| CART
    CART -->|wishlist.price-dropped| NOTIF

    MEDIA[Media] -->|media.uploaded| MEDIA
    MEDIA -->|media.transcoded| NOTIF
```

Consumers derive from `EventConsumerBackgroundService`, which subscribes on startup and keeps
processing for the lifetime of the host. Each consumer uses its own consumer group, so adding a
new subscriber never affects existing ones. `inventory.adjusted` and `cart.item-added` are
published as integration points for future consumers and analytics; nothing subscribes to them
today. `products.back-in-stock` is published once per stock-alert subscriber when a product's stock
rises from zero (a product update or a stock release, including a completed return); the alert is
then removed, and Notification turns the event into a "back in stock" notification for that user.

`products.price-dropped` is published when a product update lowers its price in the same currency
(a rise or a change of currency is not announced). Cart treats it only as a trigger: it reads the
product from Catalog again and skips the event if that price or currency is no longer current, so a
late or redelivered event does not advertise a price the shopper can no longer get. If Catalog
cannot be reached, the alert is sent with the event's price rather than lost, because consumers do
not retry. Wish-list entries retain the currency of the saved price. Price-drop comparisons and
alerts require that saved currency to match the current currency; legacy entries with unknown
saved currencies are skipped rather than inferred from Catalog. For every wish list holding the
product at a higher saved price in the same currency, Cart
publishes one `wishlist.price-dropped` event whose id is derived from the drop event and the user.
Notification uses that id as the notification id and only delivers a notification it has just
created, so a redelivered alert reaches the shopper once. The notification is titled "Price drop",
goes out on the email channel, and links to the product in the portal's inbox.

## 6. Key flows

### 6.1 Browse and add to cart

```mermaid
sequenceDiagram
    participant P as Portal
    participant G as Gateway
    participant S as Search
    participant C as Catalog
    participant R as Redis
    participant Ca as Cart
    participant K as Kafka

    P->>G: GET /api/search?q=lamp
    G->>S: GET /api/search
    S->>C: GET /api/products
    C->>R: read-through cache
    C-->>S: products
    S-->>P: ranked, paged results
    P->>Ca: POST /api/cart/{userId}/items
    Ca->>C: GET /api/products/{id}
    Ca->>K: publish cart.item-added
    Ca-->>P: updated cart
```

### 6.2 Checkout: order → payment → fulfillment

```mermaid
sequenceDiagram
    participant P as Portal
    participant O as Order
    participant C as Catalog
    participant K as Kafka
    participant Pay as Payment
    participant F as Fulfillment
    participant B as Billing
    participant I as Inventory
    participant Ca as Cart
    participant N as Notification

    P->>O: POST /api/orders
    O->>C: validate, price and reserve each line
    Note over O,C: any failure releases the lines already reserved<br/>(409 out of stock, 400 unknown product, 503 catalog unavailable)
    O->>O: subtotal − coupon + delivery fee + gift wrap + tax = total
    O->>K: orders.created
    K-->>F: create shipment
    K-->>B: draft invoice
    K-->>I: decrement stock (may emit inventory.low)
    K-->>Ca: remove the ordered lines from the cart
    K-->>N: "order placed" notification

    P->>Pay: POST /api/payments (order total and currency)
    Pay->>O: GET /api/orders/{id}
    Note over Pay,O: rejects unknown, cancelled or already-paid orders<br/>and amounts or currencies that differ from the order
    Pay->>Pay: authorize (simulated PSP)
    Pay->>K: payments.completed
    K-->>O: mark order paid, emit orders.status-changed
    K-->>B: settle invoice
    K-->>N: "payment received" notification
```

Pricing (`OrderPricing` in the order service) applies the coupon to the subtotal first; tax (by
destination, 8% when the country is missing or unknown; many countries also tax delivery and gift wrap)
is charged on the discounted subtotal. Standard delivery (5 days) costs 4.99 and is free when the
discounted subtotal reaches `Shipping:FreeShippingThreshold` (35 by default); Expedited (2 days)
and One-Day cost 9.99 and 14.99, and gift wrap adds 3.99. `POST /api/orders/quote` returns the
same breakdown, the delivery options and the estimated delivery date before anything is reserved,
reporting an unusable coupon as `couponError`; placing the order rejects that coupon with `400`.
An estimated delivery date is a calendar day sent as midnight UTC (today's UTC date plus the
speed's days), and the portal formats it, like a coupon's expiry day, in UTC so it reads as the
same day in every time zone.
Coupons (`/api/coupons`, managed on the admin *Coupons* setup page) can be a percentage or a fixed
amount, with an optional minimum subtotal and expiry date.
Fees, the free-shipping threshold and fixed coupon amounts are plain numbers applied in the order's
currency, which is the currency all of its lines are priced in. Nothing is converted, so a quote or
order whose lines use different currencies is rejected with `400`, and the portal disables
checkout for such a cart.

*Buy Now* takes the customer from the product page to checkout with just that product, and the
order is placed with `buyNow: true`. The cart consumer ignores such orders, so the customer's cart
is left as it was.

### 6.3 Cancellation and refunds

An order can be cancelled until it ships (`Created`, `AwaitingPayment`, `Paid` or `Packed`);
shipped and delivered orders are rejected with `409`. Cancelling is idempotent, and a cancelled
order cannot move to any other status. Fulfillment refuses to advance a shipment whose order is
unpaid or cancelled.

```mermaid
sequenceDiagram
    participant P as Portal
    participant O as Order
    participant C as Catalog
    participant K as Kafka
    participant Pay as Payment
    participant F as Fulfillment
    participant I as Inventory

    P->>O: POST /api/orders/{id}/cancel
    O->>K: orders.status-changed (Cancelled)
    O->>C: POST /api/products/{id}/release for each line
    K-->>Pay: refund captured payments
    Pay->>K: payments.completed (Refunded)
    K-->>F: cancel the pending or packed shipment
    K-->>I: reverse the recorded sale
```

A refund issued directly (`POST /api/payments/{id}/refund`) publishes `payments.completed` with
status `Refunded`, which cancels the order through the same path. Stock is only returned when the
order had not shipped.

Order payments retain per-attempt instrument IDs and results before recording each payment.
A recovery worker retries incomplete writes and completion publication; completion events can be
delivered more than once. Tokenized provider requests are retained for idempotent reconciliation,
including after cancellation, so access to payment-attempt storage must be restricted. Card numbers,
cardholder details, expiry and CVV are not retained: an interrupted authorization using those
fields requires manual reconciliation. Legacy attempts without recovery data and attempts whose
provider has changed also require manual reconciliation. An unknown Stripe authorization is not
retried after 23 hours, before Stripe can expire its idempotency key. Event publication is not an acknowledgement
that every downstream consumer processed the event.


### 6.4 Returns

A delivered order can be returned for 30 days after delivery (`OrderReturns.ReturnWindowDays`).
The customer requests the return with a reason (required, up to 500 characters); once the goods
arrive, a fulfillment agent (or admin) completes it from the *Returns to receive* list on the
fulfillment board. Completing a return uses the same resumable work record as cancellation, so a
retry after a partial failure never restocks a line twice.

```mermaid
sequenceDiagram
    participant P as Portal
    participant O as Order
    participant C as Catalog
    participant K as Kafka
    participant Pay as Payment
    participant I as Inventory
    participant SC as SupplyChain
    participant N as Notification

    P->>O: POST /api/orders/{id}/return (reason)
    Note over O: only Delivered orders, within 30 days of delivery
    O->>K: orders.status-changed (ReturnRequested)
    K-->>SC: record the ReturnRequested stage
    K-->>N: "order ReturnRequested" notification
    P->>O: POST /api/orders/{id}/return/complete
    O->>K: orders.status-changed (Returned)
    O->>C: POST /api/products/{id}/release for each line
    K-->>Pay: refund captured payments
    K-->>I: reverse the recorded sale
    K-->>SC: record the Returned stage
    K-->>N: "order Returned" notification
```

### 6.5 Media upload and transcoding

```mermaid
sequenceDiagram
    participant P as Portal
    participant M as Media
    participant D as Media volume
    participant K as Kafka
    participant W as TranscodingWorker
    participant N as Notification

    P->>M: POST /api/media (multipart)
    M->>D: store original under a sandboxed path
    M->>K: media.uploaded
    K-->>W: transcode to renditions
    W->>D: write renditions
    W->>K: media.transcoded
    K-->>N: "media ready" notification
```

## 7. Data design

- **MongoDB** is the system of record. Every service owns its own collections; no service reads
  another service's collection — cross-service reads go through HTTP clients
  (`CatalogClient`, `OrderClient`, `RecommendationClient`) or through events.
- **Redis** is a read-through cache in front of hot document reads
  (`MapCachedCrud<T>` in `Nakshatra.Shared.Endpoints`), with explicit invalidation on write.
- **Kafka** is the durable event log and the integration backbone.
- **A filesystem volume** holds media originals and renditions; `MediaStorage` resolves paths and
  rejects anything that escapes the configured root (path-traversal protection).
- Shared domain models live in `Nakshatra.Shared.Models.Domain`, so producers and consumers agree
  on the wire shape of events.

```mermaid
erDiagram
    USER ||--o{ CART : owns
    USER ||--o{ ORDER : places
    USER ||--o{ NOTIFICATION : receives
    USER ||--o{ ADDRESS : "ships to"
    USER ||--o| WISH_LIST : keeps
    USER ||--o{ STOCK_ALERT : subscribes
    VENDOR ||--o{ PRODUCT : sells
    PRODUCT ||--o{ CART_ITEM : "added as"
    PRODUCT ||--o| INVENTORY_ITEM : "tracked by"
    PRODUCT ||--o{ REVIEW : has
    PRODUCT ||--o{ PRODUCT_QUESTION : "asked about"
    PRODUCT ||--o{ STOCK_ALERT : "watched by"
    WISH_LIST }o--o{ PRODUCT : lists
    REVIEW ||--o{ MEDIA_ASSET : attaches
    ORDER ||--|{ CART_ITEM : contains
    COUPON |o--o{ ORDER : discounts
    ORDER ||--o| PAYMENT : "paid by"
    ORDER ||--o| INVOICE : "billed as"
    ORDER ||--o| SHIPMENT : "shipped as"
    ORDER ||--o{ SUPPLY_CHAIN_EVENT : "traced by"
```

A cart holds two lists of `CART_ITEM` lines: the items to buy and the items saved for later.

## 8. Cross-cutting concerns

These are applied uniformly through `ServiceDefaults.AddNakshatraInfrastructure` and
`UseNakshatraDefaults`:

| Concern | Implementation |
|---------|----------------|
| Configuration | `appsettings.json` plus environment variables (`Mongo__…`, `Redis__…`, `Kafka__…`) |
| Graceful degradation | Missing Mongo/Redis/Kafka configuration falls back to in-memory repository, cache and event bus |
| Health | `/health` on every service, used by Compose healthchecks and Kubernetes probes |
| Rate limiting | Fixed-window limiter per client IP, per replica (`RateLimit:PermitsPerMinute`, default 600, rejecting with HTTP 429) |
| CORS | A single `nakshatra-portal` policy driven by `Cors:AllowedOrigins` |
| Serialization | Web-style camelCase JSON with string enum converters |
| Compression | Response compression enabled by default |
| Portal hardening | nginx sets `X-Content-Type-Options`, `X-Frame-Options` and `Referrer-Policy`; hashed assets are cached immutably |

## 9. Deployment topology

```mermaid
flowchart TB
    subgraph K8s[Kubernetes namespace: nakshatra]
        ING[Ingress] --> PORTALSVC[portal Service]
        ING --> GWSVC[gateway Service]
        GWSVC --> DEPLOYS[15 service Deployments<br/>each with a ClusterIP Service]
        CM[[ConfigMap: nakshatra-config]] -.-> DEPLOYS
        SEC[[Secret: placeholder]] -.-> DEPLOYS
        DEPLOYS --> MONGO[(mongo)]
        DEPLOYS --> REDIS[(redis)]
        DEPLOYS --> KAFKA[(kafka)]
    end
```

- **Local**: `docker compose up --build` starts Mongo, Redis, Kafka, all services and the portal.
  The gateway is published on `localhost:5000` and the portal on `localhost:8080`.
- **Kubernetes**: manifests live in `infra/k8s/` — namespace, ConfigMap and Secret in
  `00-namespace-and-config.yaml`, one manifest per service, portal and ingress in
  `90-portal-and-ingress.yaml`. Discovery is DNS-based, and every routing/backing-store address
  comes from the ConfigMap so images stay environment-agnostic.
- **Images**: one parameterized `backend/Dockerfile` (`SERVICE` and `INSTALL_FFMPEG` build args)
  for every .NET 11 service; `frontend.Dockerfile` builds the portal with Node.js 26 and serves it
  from nginx 1.30. Compose runs MongoDB 9, Redis 8 and Apache Kafka 4.4 in KRaft mode (no
  ZooKeeper).

## 10. External integrations

Every third-party integration sits behind an interface and is selected by configuration. When the
credentials are absent the service falls back to its in-process behaviour, so development, CI and
the published demo run without any external accounts.

| Integration | Service | Configuration | Fallback when unconfigured |
|-------------|---------|---------------|-----------------------------|
| Stripe PaymentIntents + Refunds | Payment | `Payments__Provider=stripe`, `Payments__Stripe__SecretKey` | Simulated gateway (Luhn/expiry/CVV validation) |
| SMTP email (SendGrid, SES, Mailgun, corporate relay) | Notification | `Notifications__Smtp__Host`, `__Port`, `__UseSsl`, `__Username`, `__Password`, `__FromAddress`, `__FromName` | In-app feed only, delivery logged |
| Twilio Programmable Messaging (SMS) | Notification | `Notifications__Twilio__AccountSid`, `__AuthToken`, `__FromNumber` | In-app feed only, delivery logged |
| Outbound webhooks (Slack, Teams, partner systems) | Notification | `Notifications__Webhook__Url`, `__Token` | In-app feed only, delivery logged |

- Card data never reaches the payment service when Stripe is enabled: the portal tokenizes the
  instrument with Stripe.js and sends only the resulting payment method token, and requests that
  still carry a PAN are rejected. The returned PaymentIntent id is stored on the payment as
  `providerReference` and used for refunds and reconciliation.
- The notification service resolves recipient contact details from the user service
  (`Services__User`); a notification whose recipient has no email or phone number stays in the
  in-app feed.
- Provider errors never lose data: the notification is persisted before delivery is attempted, and
  a failed delivery falls back to the logging dispatcher.
- Secrets come from environment variables — the Kubernetes Secret in
  `infra/k8s/00-namespace-and-config.yaml` holds placeholders that must be replaced by a real
  secret store.

## 11. Design decisions and trade-offs

| Decision | Rationale | Trade-off |
|----------|-----------|-----------|
| Gateway owns all `/api/*` routing | The portal has one origin and one CORS policy, and services can move without client changes | The gateway is a shared dependency that must be scaled and monitored carefully |
| Events for write-side integration | Order placement does not block on fulfillment, billing, inventory or notifications | Downstream state is eventually consistent |
| Synchronous stock reservation when an order is placed | Customers learn about a stock-out before paying, and a failed line rolls back the others | Placing an order needs Catalog to be reachable (`503` otherwise). Stock changes are a compare-and-set on the product document that retries on conflict, so heavy demand for one product costs retries rather than overselling |
| HTTP for cross-service reads | Simple, and avoids duplicating product data into search, cart and order | The read path depends on Catalog availability, mitigated by Redis caching |
| Database per service, no shared collections | Preserves service autonomy and independent schema evolution | Cross-domain queries must be composed by the caller |
| In-memory fallbacks for Mongo/Redis/Kafka | Fast local development and cheap integration tests without infrastructure | Fallback behaviour is single-process only and must never be used in production |
| Minimal APIs plus a shared `ServiceDefaults` | Little boilerplate and consistent cross-cutting behaviour across 16 processes | The shared library is a coupling point that must stay thin and stable |
| Filesystem media storage with sandboxed paths | Keeps the stack runnable anywhere | Object storage would be required for multi-replica production media |
| Third-party integrations behind interfaces, enabled by configuration | Stripe, SMTP, Twilio and webhook receivers can be swapped or disabled per environment, and tests need no credentials | A provider that is misconfigured silently falls back, so configuration must be verified per environment |
| Rating aggregates stored on the product document | Search can filter and sort by rating, and product cards show stars, without reading every review | Each new review re-reads all of the product's reviews to recompute the aggregate. Only the two aggregate fields are written, with a compare-and-set that retries on conflict, so a concurrent review or stock change is never overwritten |
| One server-side pricing implementation for quotes and orders | The total shown at checkout is the total charged, and the coupon is re-validated when the order is placed | Delivery and gift-wrap fees are constants and only the free-shipping threshold is configurable. Fees, the threshold and coupon amounts are plain numbers in the order's currency with no conversion, so lines priced in different currencies cannot be ordered together |
| Verified Purchase re-checked in the background | A review is accepted even while the order service is down | The badge appears only after a later check (every 30 seconds per catalog replica) reaches the order service; until then the review shows as unverified |
| Personas picked in the portal instead of sign-in | Anyone can explore every role of the demo without creating accounts | There is no server-side authentication or authorization: services trust the user ids in requests, so for example `GET /api/products/{id}/reviews?userId=` tells anyone whether that user voted a review helpful. Production needs an identity provider and per-endpoint authorization |
| Recently viewed products kept in the browser | No storage or request per product view | The history does not follow a shopper to another browser or device. *Inspired by your browsing history* sends the viewed ids (up to 10) with each request, so the server keeps no profile either |
| Comparison list and theme choice kept in the browser | Comparing and switching themes need no server state | Neither follows a shopper to another device; the comparison list stores only ids, names and image URLs, and the comparison page reads current prices and stock from Catalog |
| Search facets counted per request, each ignoring its own filter | A shopper sees what picking another category or rating would return, not only the value already chosen | Each facet filters the catalog snapshot again, which is fine at demo scale; a large catalog needs a search engine that computes facets natively |
| Bundle adds are all-or-nothing | *Frequently bought together* never leaves a half-added bundle in the cart | One sold-out product refuses the whole request (`409`), so the portal leaves sold-out products out of the bundle before asking |
| Demand history counts net sales | Orders cancelled before shipping and returned orders are reversed, so forecasts and reorder suggestions follow what customers kept | A product with many returns looks less in demand than its order volume suggests |
