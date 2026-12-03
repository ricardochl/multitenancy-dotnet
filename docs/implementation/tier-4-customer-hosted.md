# Nivel 4 · Infraestructura del cliente

Igual que el nivel 3, pero en la infraestructura del cliente y **operado por el cliente**. Yalo no tiene acceso a su base ni a sus datos. Por eso este nivel es el más autónomo: el catálogo es una configuración local y crear organizaciones no depende de la central en cada alta.

## Cómo funciona

- **Catálogo:** `CatalogSource = Configuration`. Las bases, organizaciones y flags del cliente viven en su configuración. No llama a la central para conocer a sus organizaciones.
- **Ids de organización:** `LocalPool`. El cliente se registra y crea sus organizaciones solo; cada alta toma el siguiente id de una **reserva** que Yalo le prestó (ver [IDs de organización](../organization-ids.md)).
- **Renovación:** cuando la reserva baja del 20%, el despliegue pide otra a la central si tiene conexión. Si no, Yalo la repone a mano.
- **Seguridad:** la central nunca confía en el emisor de tokens del cliente. Sus tokens solo valen en su despliegue.

## 1. Alta del cliente (Yalo, en la central)

```sql
-- la celda del cliente
insert into catalog.cells values ('grupo_comidas', 'Grupo Comidas', 'https://api.grupocomidas.example');

-- una reserva inicial de ids
select array_agg(x) from catalog.lease_tenant_ids('grupo_comidas', 1000) x;
-- → {10001,10002,...,11000}
```

Guarda el arreglo para cargarlo en el paso 3. Los ids quedan en `catalog.tenant_id_leases` registrados a esa celda: nadie más puede usarlos.

Si el cliente tendrá renovación automática, emite una credencial con `cell_id = grupo_comidas` y `scope = "catalog:allocate"` (sin `tenant_id`). **Este paso debe quedar hecho antes de entregar el despliegue**: es lo que garantiza que sus ids no choquen con los de nadie.

## 2. Base del cliente

```bash
for f in db/business/*.sql; do psql "$NEGOCIO_ADMIN" -v ON_ERROR_STOP=1 -f "$f"; done
```

`004_tenant_id_pool.sql` crea la reserva (`sec.tenant_id_pool`). La tabla de organizaciones del producto debe tener el id **sin identity** (`ValueGeneratedNever()` en EF Core): un insert que se salte la reserva falla por id nulo.

## 3. Cargar la reserva

```sql
select sec.add_tenant_ids(array[10001,10002 /* ... */, 11000]);
select sec.tenant_id_pool_remaining();   -- 1000
```

Repetir la carga es seguro: un id que ya está en la reserva se ignora.

## 4. Configuración

```json
{
  "MultiTenancy": {
    "CatalogSource": "Configuration",
    "CellId": "",
    "MaxTokenLifetimeMinutes": 60,
    "Catalog": {
      "ApiUrl": "https://api.grupocomidas.example",
      "Databases": [ { "DatabaseId": "main", "WriteConnectionName": "BusinessCustomerHosted" } ],
      "Tenants": [
        { "TenantId": 10001, "Name": "Comidas Centro", "Tier": "CustomerHosted", "DatabaseId": "main", "Plan": "pro" }
      ],
      "FeatureFlags": [ { "Key": "new_cash_close", "DefaultOn": true } ]
    },
    "IdAllocator": {
      "Mode": "LocalPool",
      "PoolConnectionName": "BusinessCustomerHosted",
      "LeaseSize": 1000,
      "LowStockPercent": 20
    },
    "CentralApi": {
      "Url": "https://central.ejemplo.com/catalog",
      "AccessToken": "(credencial con scope catalog:allocate)"
    }
  },
  "ConnectionStrings": {
    "BusinessCustomerHosted": "Host=...;Database=...;Username=app_business;Password=..."
  },
  "Jwt": { "Issuer": "grupocomidas", "Audience": "yalo-grupo-comidas" }
}
```

Sin conexión a la central, omite `CentralApi`: la reserva no se renueva sola y Yalo la repone a mano.

## 5. Código

```csharp
builder.Services.AddMultiTenancy(builder.Configuration);
builder.Services.AddTenantIdAllocation(builder.Configuration);   // modo LocalPool: allocator + renovación + health

app.MapTenantContext();
app.MapTenantHealthChecks();
app.MapHealthChecks("/health/ids", new() { Predicate = c => c.Tags.Contains("ids") });
```

## 6. Crear una organización (lo hace el cliente)

1. `ITenantIdAllocator.NextAsync()` toma el siguiente id de la reserva (`sec.take_tenant_id()`). Dos altas a la vez nunca reciben el mismo.
2. Se crea la organización con ese id explícito.
3. Se agrega al `Catalog:Tenants` de la configuración y se reinicia (o recarga) el despliegue.

## 7. Operación

- `/health/ids` responde `Degraded` cuando la reserva está baja o vacía. Con la reserva vacía, **solo falla crear organizaciones** (`TenantIdPoolExhaustedException`); el resto sigue funcionando.
- La renovación escribe en el log (`Tenant ID pool refilled`) y, si falla, deja un error y reintenta en el siguiente ciclo.

## Lo que Yalo no puede controlar

La base es del cliente. Si alguien inserta a mano una organización con un id ya usado, no hay forma técnica de impedirlo desde fuera. La garantía es que **todo id válido sale del catálogo y está registrado a su celda**, y que cuando una organización de este nivel entre a Yalo (migración, facturación, reportes) la central valide su id antes de aceptarla. Ver [IDs de organización](../organization-ids.md).

## Errores comunes

- Entregar el despliegue sin cargar la reserva: la primera alta falla con `TenantIdPoolExhaustedException`.
- No registrar la celda y la reserva en la central antes de entregar: los ids no quedan garantizados.
- Dejar que la tabla de organizaciones genere ids sola (con identity o `serial`): se saltaría la reserva y podría repetir ids.

## Conexión a la base de datos

Este nivel es del cliente: **Yalo no conoce ninguna credencial de su base**.

- **Quién las crea:** el cliente (su DBA o su equipo de infraestructura). **Dónde viven:** en su propio gestor de secretos, y las carga a la API como `ConnectionStrings:BusinessCustomerHosted`.
- **Cuenta de negocio:** `app_business`, sin `BYPASSRLS` y sin ser dueño de las tablas, creada al aplicar `db/business/*.sql`. Las mismas funciones de la reserva de ids (`sec.take_tenant_id` y compañía) se le otorgan a ese rol; si usas otra cuenta para `IdAllocator:PoolConnectionName`, debe tener esos permisos.
- **Migraciones:** el cliente aplica los scripts de la versión que se le entrega con un rol dueño del esquema, distinto de `app_business`. La API no debe poder cambiar el esquema.
- **No hay cuenta de catálogo:** el catálogo es la configuración local. La única credencial hacia Yalo es la de renovar la reserva de ids (`MultiTenancy__CentralApi__AccessToken`, scope `catalog:allocate`, sin `tenant_id`), y es opcional. No lleva contraseñas de base.
- **Pool:** un pool por cadena de conexión. Ajusta `Maximum Pool Size` a las instancias de la API del cliente. Sin `Multiplexing` ni `No Reset On Close`, y sin PgBouncer en modo transacción. Ver [security.md](../security.md).
- Si el cliente usa Aurora, la autenticación IAM evita guardar contraseñas; se integra con su propia implementación de `IConnectionStringProvider`. Ver [auth.md](../auth.md).
