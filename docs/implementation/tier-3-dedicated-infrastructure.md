# Nivel 3 · Infraestructura dedicada

Una API, workers y bases propias, en una infraestructura aparte **operada por Yalo**. Corre el mismo código; la diferencia es que no lee el catálogo de la base central sino que lo **descarga** de la central: solo la parte de su celda.

## Cómo funciona

- El despliegue pregunta la versión del catálogo de su celda (`GET /catalog/version`) y descarga solo esa celda cuando cambia (`GET /catalog`). Las organizaciones de otros clientes nunca le llegan, y solo recibe los flags encendidos para sus organizaciones.
- Cada descarga buena queda en un archivo local (`SnapshotPath`). Ese archivo solo se usa **al arrancar** si la central no responde; con el despliegue ya en marcha, un fallo de la central deja el catálogo en memoria tal como está.
- Refresco normal: una vez al día. Para un cambio urgente (kill switch, suspensión), un operador llama `POST /catalog/sync`.
- Las organizaciones nuevas piden su id a la central (`POST /catalog/tenant-ids`). Si la central no responde, solo falla crear organizaciones.

## 1. En la central (una vez por cliente)

```sql
insert into catalog.cells values ('bodega', 'Infraestructura dedicada de la cadena', 'https://bodega.api.ejemplo.com');
insert into catalog.databases values ('bodega_main', 'bodega', 'Base principal', 'BusinessTier3', null);
```

Emite la **credencial de despliegue** (un token con `cell_id = bodega` y `scope = "catalog:read catalog:allocate"`, sin `tenant_id`) y entrégala por el gestor de secretos. El endpoint de la central la acepta solo con esos dos requisitos, y la celda sale del token, no de la URL.

## 2. En la infraestructura del cliente

```bash
for f in db/business/*.sql; do psql "$NEGOCIO_ADMIN" -v ON_ERROR_STOP=1 -f "$f"; done
```

```json
{
  "MultiTenancy": {
    "CatalogSource": "CentralApi",
    "CellId": "bodega",
    "RefreshIntervalSeconds": 86400,
    "MaxTokenLifetimeMinutes": 60,
    "CentralApi": {
      "Url": "https://central.ejemplo.com/catalog",
      "AccessToken": "(del gestor de secretos)",
      "SnapshotPath": "/var/lib/miapp/catalog-snapshot.json"
    },
    "IdAllocator": { "Mode": "CentralApi" }
  },
  "ConnectionStrings": {
    "BusinessTier3": "Host=...;Database=...;Username=app_business;Password=..."
  },
  "Jwt": { "Issuer": "...", "Audience": "yalo-bodega" }
}
```

- `SnapshotPath` debe estar en un volumen que sobreviva a los reinicios. Sin él, el despliegue no arranca si la central está caída.
- La audiencia es propia: un token emitido para la central no vale aquí, y al revés. Cuando una organización llega al despliegue equivocado, el middleware responde **421** con la URL correcta.

## 3. Código

```csharp
builder.Services.AddMultiTenancy(builder.Configuration);
builder.Services.AddTenantIdAllocation(builder.Configuration);   // modo CentralApi

app.MapTenantContext();
app.MapTenantHealthChecks();
app.MapCatalogSync();     // POST /catalog/sync, solo operadores (scope catalog:sync)
```

## 4. Dar de alta una organización

1. La aplicación pide su id: `ITenantIdAllocator.NextAsync()` hace `POST /catalog/tenant-ids?count=1` y la central presta un id a la celda `bodega`.
2. Se crea la organización con ese id explícito.
3. En la central se registra la organización en `catalog.tenants` apuntando a `bodega_main`. El trigger acepta el id porque está prestado a esa celda.
4. Llama `POST /catalog/sync` para que el despliegue la vea ya (o espera al refresco diario).

## 5. Verificación

- `GET /health/ready` responde 200 con la central arriba, y el despliegue sigue sirviendo si la central cae después.
- Reinicia con la central apagada: debe arrancar con la copia local. Sin copia local, no arranca (es lo esperado).
- Un token de un usuario de otra celda recibe 421.
- `POST /catalog/sync` con un token de usuario recibe 403.

## Errores comunes

- Credencial de despliegue sin el scope `catalog:allocate`: el catálogo se descarga pero crear organizaciones falla con 403.
- `SnapshotPath` en un disco efímero: la copia se pierde al reiniciar.
- Mantener `TenantIdRange` de un bloque anterior: con fuente `CentralApi` ya no se aplica; quítalo para no confundir.

## Conexión a la base de datos

Este despliegue vive en una infraestructura aparte, así que **tiene sus propias cuentas y sus propios secretos**, separados de los de la central:

- **Quién las crea:** Yalo, con el Terraform del ambiente. **Dónde viven:** en el gestor de secretos de la cuenta del cliente (por ejemplo, Secrets Manager de esa cuenta de AWS). La central no conoce estas contraseñas, ni ellos las de la central.
- **Cuenta de negocio:** `app_business`, sin `BYPASSRLS` y sin ser dueño de las tablas, una por base. Se carga como `ConnectionStrings:BusinessTier3` (el nombre que registra el catálogo central en `catalog.databases`). Si hay más de una base en la celda, una cuenta y un secreto por base.
- **No hay cuenta de catálogo:** el despliegue no lee la base de catálogo. Descarga su parte por el endpoint de la central con la **credencial de despliegue** (token con `cell_id` y los scopes `catalog:read catalog:allocate`), guardada también en el gestor de secretos como `MultiTenancy__CentralApi__AccessToken`. Esa credencial no contiene contraseñas de base; si se compromete, se emite otra y se revoca la anterior.
- **Migraciones:** las aplica el rol `yalo_migrator` desde el pipeline de Yalo; la API no puede cambiar el esquema.
- **Pool:** un pool por cadena de conexión. Ajusta `Maximum Pool Size` a las instancias de la celda. Sin `Multiplexing` ni `No Reset On Close`, y sin PgBouncer en modo transacción. Ver [security.md](../security.md).
- Cada ambiente usa los mismos nombres de conexión con sus propias credenciales; rotar una contraseña no toca el catálogo ni la central. Ver [auth.md](../auth.md).
