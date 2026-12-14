# Dashboard HTTP errors

`wiki serve` returns RFC 9457 `application/problem+json` for application
errors. Use `type` or `code` to identify the problem. The type URI resolves to
the matching heading on this page. The CLI and MCP contracts are unchanged.

```json
{
  "type": "https://github.com/JoranBergfeld/llm-wiki/blob/main/docs/dashboard-http-errors.md#vault-busy",
  "title": "Vault busy",
  "status": 503,
  "detail": "Another operation holds the vault lock. Try again shortly.",
  "instance": "/api/status",
  "code": "vault-busy",
  "retryAfterSeconds": 2
}
```

## invalid-source

400. The route requires a source ULID. Use an ID from `GET /api/status`.

## invalid-host

403. Use the local URL printed at startup. Accepted host names are
`127.0.0.1` and `localhost`.

## not-found

404. The route is outside the dashboard's fixed set of resources and queries.

## source-not-found

404. The requested source could not be resolved. The `sourceId` extension
contains its ID. Refresh the inventory.

## method-not-allowed

405. Only GET is supported. The response includes `Allow: GET`.

## vault-busy

503. The request timed out waiting for the vault lock or encountered
interrupted-write recovery. The integer `retryAfterSeconds` extension and
the `Retry-After` header give the suggested delay in seconds.

## read-failed

500. A resource or vault read failed. Inspect the vault configuration and
run the corresponding CLI read for diagnostics. Keep previous data marked
as stale until a successful refresh.
