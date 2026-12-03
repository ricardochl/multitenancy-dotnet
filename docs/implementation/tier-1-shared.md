# Nivel 1 · Compartido

La mayoría de las organizaciones. Una sola API, una sola base de negocio y la base de catálogo, todo operado por Yalo. Los datos de cada organización los separa RLS por `tenant_id`.

Este despliegue **es la central**: aloja el catálogo, la secuencia de ids y los endpoints que usan los niveles 3 y 4.

## 1. Bases de datos

```bash
# catálogo (una vez)
for f in db/catalog/*.sql; do psql "$CATALOGO_ADMIN" -v ON_ERROR_STOP=1 -f "$f"; done
# negocio compartida (una vez)
for f in db/business/*.sql; do psql "$NEGOCIO_ADMIN" -v ON_ERROR_STOP=1 -f "$f"; done
```

- Antes de aplicar `004_tenant_id_allocation.sql`, cambia `start 10000` de `catalog.tenant_id_seq` por el **mayor id de organización en uso + un margen**.
- La API usa `catalog_reader` (solo lectura) para el catálogo, `catalog_allocator` solo para pedir ids, y `app_business` (sin `BYPASSRLS`, no dueño) para el negocio.

## 2. Configuración

```json
{
  "MultiTenancy": {
    "CatalogSource": "Database",
    "CatalogConnectionName": "Catalog",
    "CellId": "central",
    "RefreshIntervalSeconds": 10,
    "MaxTokenLifetimeMinutes": 60,
    "IdAllocator": { "Mode": "CatalogSequence", "CatalogAllocatorConnectionName": "CatalogAllocator" }
  },
  "ConnectionStrings": {
    "Catalog": "Host=...;Database=catalog;Username=catalog_reader;Password=...",
    "CatalogAllocator": "Host=...;Database=catalog;Username=catalog_allocator;Password=...",
    "BusinessShared": "Host=...;Database=business_shared;Username=app_business;Password=..."
  },
  "Jwt": { "Issuer": "...", "Audience": "yalo-central" }
}
```

Las contraseñas van en el gestor de secretos, no en el archivo. La cadena de negocio no puede usar `Multiplexing` ni `No Reset On Close` (la librería la rechaza).

## 3. Código

```csharp
builder.Services.AddMultiTenancy(builder.Configuration);
builder.Services.AddTenantIdAllocation(builder.Configuration);      // ids de organizaciones nuevas
builder.Services.AddTenantIdLeaseIssuer(builder.Configuration);     // central: presta ids a niveles 3 y 4

app.UseAuthentication();
app.UseMultiTenancy();
app.UseAuthorization();

app.MapTenantContext();
app.MapTenantHealthChecks();
app.MapCatalogEndpoint();      // el catálogo de cada celda (nivel 3)
app.MapCatalogSync();          // sincronización a demanda (operador)
app.MapTenantIdLeases();       // reservas de ids (niveles 3 y 4)
```

## 4. Dar de alta una organización

1. **Pide el id** con `ITenantIdAllocator.NextAsync()` y créala con ese id explícito (la columna no tiene identity).
2. **Regístrala en el catálogo:**

   ```sql
   insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
   values (:id, 'Fogon Grill', 1, 'shared', 'pro');
   ```

3. La API la ve en `RefreshIntervalSeconds` (10 s por defecto).

## 5. Verificación

- `db/tests/run.sh` pasa en el pipeline.
- `select * from sec.security_gaps` devuelve 0 filas en la base de negocio.
- `GET /health/ready` responde 200; `/health/live` no revisa nada.
- Un token de otra audiencia recibe 401, y uno sin `tenant_id` no llega a los datos.

## Errores comunes

- Crear la organización sin el allocator: la base lo rechaza (id nulo, porque la columna no tiene identity). Es lo esperado.
- Dejar `start 10000` sin revisar: si ya hay ids mayores, `next_tenant_id()` los salta, pero conviene arrancar por encima.
- Usar una cadena de conexión con permisos de dueño: RLS no se aplicaría igual de estricto. Usa `app_business`.
