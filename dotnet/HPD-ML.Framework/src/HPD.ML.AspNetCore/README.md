# HPD-ML-AspNetCore

Serves saved models over HTTP, on [`HPD-ML-Runtime`](../HPD.ML.Runtime/README.md).

```csharp
builder.Services.AddHPDML(ml => ml.AddModel("shop", "models/shop.zip"));

var app = builder.Build();
app.MapHPDML().RequireAuthorization();
```

| Address | What it does |
|---|---|
| `GET /health` | 200 when the configured models are served |
| `GET /models`, `GET /models/{name}` | versions, sizes, what each operation takes and gives |
| `GET /openapi.json` | the same as an OpenAPI description |
| `POST /models/{name}/{operation}` | asks a model |

```http
POST /models/shop/recommend
{"rows": [{"User": "anna"}], "settings": {"count": 20}}

{"version": "9f2c…", "rows": [{"Items": ["tea", "cup"], "Scores": [4.5, 4.1], "Known": true}]}
```

A model that takes files, such as photos, is sent `multipart/form-data`: a part named `request` with the JSON, and a part
for each file, which the JSON names. A file is never a path, so a caller cannot make the server read its own files.

Refusals are `application/problem+json`: 400 names each bad value; 404 for an unknown model or operation; 413 for too
many rows or bytes (`MaxRequestBytes`, 16 MB); 415; 422 when the model cannot answer the rows; 429 when it is busy.

## Versions

With `MapHPDMLManagement`, a new version can be tried before it serves:

| Request | Effect |
|---|---|
| `PUT /models/{name}` `{"file": "v2.zip", "share": 0.1}` | a tenth of calls |
| `PUT /models/{name}` `{"file": "v2.zip", "shadow": true}` | runs on copies and is compared |
| `POST /models/{name}/promote` `{"version": "..."}` | that version serves |
| `DELETE /models/{name}/versions/{version}` | drops it |

`GET /models/{name}` lists the versions and how a shadow compares. A request may carry a `"key"` beside `"rows"`, so
that the same caller gets the same version.

## Drift

`GET /models/{name}/drift` says how far the last day of requests and answers is from the training data: per column a
`state`, a `distance` and the rows counted. It gives no value of the training data.

## Sessions

For a stateful operation: push rows as they arrive, and the model carries on from where it was.

```http
POST   /models/sales/forecast/sessions            {"key": "store-7"}     → 201 {"id": "store-7", ...}
POST   /models/sales/forecast/sessions/store-7    {"rows": [...]}        → the answer
DELETE /models/sales/forecast/sessions/store-7
```

Without a `key` the id is a long random one. **Anyone who may call the server may use any session whose id they know**, so
do not name sessions so that one user can guess another's, or check who asks before the request gets here. To keep
sessions across restarts: `ml.Runtime = new() { StateStore = new FileStateStore("sessions") }`.

## Learning

For a model loaded with `Learning`, each answer has an `id`, and:

```
POST /models/price/feedback   {"id": "…", "rows": [{"Price": 310000}], "which": [0]}
```

`which` is left out when there is a row for each row of the call. Numbers are taken as `float`.
`POST /models/price/update` trains a new version and `DELETE /models/price/feedback/{id}` forgets the rows of a call; both
are mapped with the management routes.

## Changing what is served

Not mapped unless asked for. Give it a folder; callers name a file in it.

```csharp
builder.Services.AddHPDML(ml => ml.ModelFolder = "models");
app.MapHPDMLManagement().RequireAuthorization("admin");
```

`PUT /models/{name}` with `{"file": "shop-v2.zip"}` loads or replaces; `DELETE /models/{name}` stops serving.

## To know

- **Nothing is protected until you say so.** Without `RequireAuthorization()`, anyone who reaches the server may call it.
- Descriptions of a model list the values it knows for a category, such as city names from the training data.
- Streaming, drift and feedback are not served yet.
