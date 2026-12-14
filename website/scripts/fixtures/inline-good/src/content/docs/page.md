# Inline blocks that pass

```json
{ "name": "posts", "columns": [] }
```

```yaml
name: one
---
name: two
```

```http
POST /v1/projects HTTP/1.1
Content-Type: application/json

{ "name": "Todo" }
```

```http
GET /v1/projects?limit=50&cursor=abc HTTP/1.1
GET /v1/db/tables/posts
GET /v1/storage/documents/files/fil_…/url?expires_in=600
POST /mcp
GET /fn/hello
```

1. A block inside a list item:

   ```json
   {
     "nested": true
   }
   ```

```jsonc
{ "not": "parsed" } // jsonc is left alone
```
