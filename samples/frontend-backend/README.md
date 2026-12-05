# Frontend/backend telemetry playground

This .NET 10 sample exercises the out-of-process tracing relay in Tye2. The apps
use the built-in ASP.NET Core and HttpClient diagnostics; they do not register
their own OpenTelemetry exporters.

From the repository root, build and run the current CLI (Docker is needed for Zipkin):

```powershell
dotnet build src/tye2/tye2.csproj
dotnet src/tye2/bin/Debug/net10.0/tye2.dll run samples/frontend-backend/tye-zipkin.yaml
```

Open the frontend URL from the Tye2 dashboard. `/` keeps the original sample
response, `/healthz` is the health check, and `/telemetry` lists the scenarios.
Zipkin is available at <http://localhost:9411>.

## Shop API for manual testing

Open [shop.http](shop.http) in a REST client such as Visual Studio, Rider or the
VS Code REST Client extension. Set `@frontend` to the frontend HTTP URL from the
dashboard and send individual requests. The file includes valid queries and JSON
bodies, invalid fields, malformed JSON, unsupported content types and business errors.

All `/api` calls go through the frontend to the backend. The frontend preserves
the backend's HTTP status, JSON body and relative `Location` header, including
`application/problem+json` responses with validation `errors` or business error
`title`/`detail`. Use the browser network inspector or REST client's response view
to inspect them. The apps log method/path/status and order events without logging
request bodies.

| Method and frontend path | Input | Result |
| --- | --- | --- |
| `GET /api/products` | Optional `search`, `maxPrice` query filters | Products, current stock, total and USD currency |
| `GET /api/orders` | Optional `customerId`, `status=pending\|cancelled`, `page=1`, `pageSize=10` (1–50) | Filtered, paginated orders |
| `GET /api/orders/{id}` | Integer order ID | Order or 404 |
| `POST /api/orders` | JSON `customerId`, `items: [{productId, quantity}]`, optional `paymentMethod` | 201 with order total and Location; inventory reserved |
| `POST /api/orders/{id}/cancel` | No body | 200 and inventory restored; repeat returns 409 |

The backend starts with order **1000** for customer **alice**, coffee mugs (product
**1**, $25, 9 available), notebooks (**2**, $8, 20 available) and sold-out headphones
(**3**, $120). Use `paymentMethod: "card"` (the default) for success or `"declined"`
to simulate a 422 payment failure. No real payments are made. Unknown product/order
IDs return 404; insufficient stock returns 409. Invalid query/body values and
malformed JSON return 400; non-JSON create bodies return 415. Failed creates leave
orders and stock unchanged.

State lives in memory per backend process and resets when it restarts. Use one
backend replica for consistent manual tests. Successful creates consume stock,
so cancel them or restart before repeating examples indefinitely. This sample
has no authentication or database.

For a quick PowerShell 7 check:

```powershell
$frontend = 'http://localhost:REPLACE_WITH_FRONTEND_PORT'
Invoke-RestMethod "$frontend/api/products?search=mug&maxPrice=30"
$body = '{"customerId":"alice","items":[{"productId":2,"quantity":2}]}'
$created = Invoke-WebRequest "$frontend/api/orders" -Method Post -ContentType 'application/json' -Body $body
$created.StatusCode                  # 201
$created.Headers.Location            # /api/orders/{id}
Invoke-RestMethod "$frontend/api/orders?page=0" -SkipHttpErrorCheck | ConvertTo-Json -Depth 6
Invoke-RestMethod "$frontend/api/orders/999999" -SkipHttpErrorCheck
```

The business API and its proxy contain no explicit tracing instrumentation or
custom trace headers. Tye2 collects the built-in ASP.NET Core and HttpClient
diagnostics out of process. In Zipkin, search by service `frontend` and request
time to find the frontend SERVER → frontend CLIENT → backend SERVER chain for
both successful and rejected requests. Backend validation errors therefore
exercise the complete relay too. If the backend is unreachable, the frontend
returns a 502 ProblemDetails response. ASP.NET Core may include its standard
`traceId` field in ProblemDetails automatically.

GET query strings are retained in the existing `http.url` tag. The Zipkin YAML
enables `TYE2_TRACE_HTTP_BODIES=true` for request capture and
`TYE2_TRACE_HTTP_RESPONSE_BODIES=true` for response capture in both apps. Tye2 automatically injects
its diagnostics assembly into opted-in local ASP.NET Core projects targeting .NET 10 or later using
a runtime startup hook and an ASP.NET Core hosting startup filter. Applications
need no capture code, middleware registration, package or project references.
Injected middleware captures JSON bytes as the app reads requests or writes
responses and emits diagnostic events; `TracingSink` attaches them to the matching
SERVER span as `http.request.body` and `http.response.body`. Request capture works
for POST, PUT, PATCH, DELETE and any other method with a consumed JSON body.
Responses can be captured for any method that returns JSON, including GET. No tracing code is needed in the business endpoints or proxy.
Capture is limited independently to 4 KiB per direction, with
`http.request.body.truncated` and `http.response.body.truncated` flags. A truncated prefix may not be valid JSON. Empty, unread and non-JSON
bodies are omitted, as are compressed and explicitly non-UTF-8 requests.
HEAD responses, no-body statuses, protocol upgrades, SSE, file sends and responses
with buffering explicitly disabled are omitted. Aborted or unhandled failed
responses are omitted too. Outgoing CLIENT span bodies are not captured.
Both settings default to false and work independently; the existing request flag
does not enable response capture. Capture runs only while a payload
listener is attached. Use synthetic data: captured JSON is not redacted.

Zipkin tracing must also be configured (`tye-zipkin.yaml` does this automatically).
Containers, arbitrary executables, runtimes below .NET 10 and Native AOT are unsupported.
The injector targets .NET 10 and allows newer target frameworks; end-to-end
capture has currently been verified on .NET 10, not .NET 11 or later.
Existing startup hooks are preserved, and hosting-startup prevention/exclusion
settings are respected. A missing injector or unsupported local project emits a
warning and continues without body capture. A single-file CLI distribution must
retain `Tye2.Hosting.HttpDiagnostics.dll` beside the executable. Restart Tye2 with
the current build and send new requests; previously stored traces are unchanged.

Tye2 stages an immutable, content-versioned copy of the injector under the current
user's temporary directory before launching services. Child processes load that
copy, allowing the original publish directory to be updated on Windows. Services
started with older builds that loaded the publish DLL directly must be stopped
once before updating that DLL. Running services keep their existing injector
version until restarted.

## Scenarios

Each scenario returns JSON with elapsed time, call attempts, status codes and
backend results. Every run makes real HTTP calls between the services. Neither
application accesses activities, configures tracing, or adds trace IDs to its
responses or logs; Tye2 supplies tracing externally.

| Frontend path | Result | Expected spans in one trace |
| --- | --- | --- |
| `/telemetry/success` | One backend call, HTTP 200 | 3 |
| `/telemetry/slow` | Backend waits 750 ms, HTTP 200 | 3; backend duration at least 750 ms |
| `/telemetry/parallel` | Three concurrent calls, waiting 100/200/300 ms | 7; overlapping client and backend spans |
| `/telemetry/retry` | Deliberate 503, 100 ms pause, then a successful call; frontend returns 200 | 5; two sequential client/backend pairs |
| `/telemetry/error` | Backend and frontend both return HTTP 503 | 3; server `http.status_code` tags are 503 |

The retry is deterministic and local to each request, so it also works with
multiple backend replicas. An unknown scenario returns 404.

Generate traffic using the frontend's HTTP URL from the dashboard:

```powershell
$frontend = 'http://localhost:REPLACE_WITH_FRONTEND_PORT'
foreach ($scenario in 'success', 'slow', 'parallel', 'retry', 'error') {
    $result = Invoke-RestMethod "$frontend/telemetry/$scenario" -SkipHttpErrorCheck
    $result | ConvertTo-Json -Depth 6
}
```

`-SkipHttpErrorCheck` requires PowerShell 7 and allows inspecting the deliberate
503 response. Or open each path in a browser. To exercise the backend directly,
visit its dashboard URL at `/telemetry/work?delayMs=500&statusCode=503`.
`delayMs` accepts 0–2000 and `statusCode` accepts 200 or 503; invalid values return 400.

## What to check

Wait for the diagnostics attachment before generating traffic (a startup request
can be missed). Allow at least a second for batch export, then search Zipkin by
service `frontend` and request time.

- The trace contains service names `frontend` and `backend`.
- Every frontend CLIENT span has the frontend SERVER span as its parent.
- Each backend SERVER span has the corresponding frontend CLIENT span as its
  parent. All spans in the chain share the same trace ID in Zipkin.
- Slow and parallel calls have the expected durations and overlap. Retry calls
  have different span IDs, share a frontend parent and appear in sequence.
- Server spans retain `http.method`, `http.url`, `http.path` and
  `http.status_code`; client spans retain `http.method` and `http.url`.
- The dashboard logs contain scenario names, call attempts and elapsed times.
  The simulated failure emits a backend warning. Repeated requests
  also exercise the existing ASP.NET Core/runtime counters in the dashboard.

The current relay exports HTTP spans plus the request payload event described
above: custom `ActivitySource` spans, activity events, baggage and other custom
tags are not forwarded. It preserves the migration's
existing `Ok` span status even for a 503; use server `http.status_code` tags and
logs to check failures. Custom metrics and logs are not exported to Zipkin.
The direct Zipkin exporter in OpenTelemetry 1.20.0 is deprecated; this sample
checks the existing Zipkin integration while it remains supported.
