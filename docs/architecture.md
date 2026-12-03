# Arquitectura

La librería responde tres preguntas en cada request:

1. **¿De qué organización (tenant) es?** La saca del token y la valida contra el catálogo.
2. **¿A qué base se conecta?** La que el catálogo le asigna a esa organización, en escritura o en réplica.
3. **¿Qué flags tiene encendidos?** Se evalúan en memoria con las reglas del catálogo.

Ninguna de las tres consulta una base por request: el catálogo vive en memoria y se refresca en segundo plano.

## Piezas

```mermaid
flowchart LR
    subgraph App["API (ASP.NET Core)"]
        MW[TenantMiddleware] --> CTX[TenantContext]
        CTX --> EP[Endpoints / controladores]
        EP --> FF[IFeatureFlags]
        EP --> DB[DbContext de negocio]
        EP --> TC[ITenantConnections]
        DB --> INT[TenantConnectionInterceptor]
        CACHE[CachedTenantCatalog] --> MW
        CACHE --> FF
        CACHE --> INT
        REF[CatalogRefreshService] --> CACHE
    end
    REF -- "cada N s: ¿versión?" --> SRC[(Catálogo: base o configuración)]
    INT -- "app.tenant_id" --> BIZ[(Base de negocio con RLS)]
    TC -- "app.tenant_id" --> BIZ
```

| Pieza | Qué hace |
| --- | --- |
| `TenantContext` | La organización del request: id, nombre, nivel, estado, plan, base, usuario. Uno por request (scoped). Solo lo llena la librería. |
| `TenantMiddleware` | Después de `UseAuthentication`. Lee el claim del token, busca la organización en el catálogo y llena el contexto. Responde 403 si no existe, no tiene base o está suspendida, 401 si el token vive más de `MaxTokenLifetimeMinutes`, y 423 si está migrando y el request escribe. |
| `ITenantCatalog` | Única puerta al catálogo. Organizaciones, bases y reglas de flags, en memoria. |
| `ICatalogSource` | De dónde sale el catálogo: la base de catálogo (`DatabaseCatalogSource`, niveles 1 y 2), el endpoint central con copia local (`CentralApiCatalogSource`, nivel 3) o la configuración (`ConfigurationCatalogSource`, nivel 4). |
| `CatalogRefreshService` | Carga el catálogo al arrancar y cada `RefreshIntervalSeconds` (de 1 segundo a 1 día) revisa la versión. Si cambió, recarga. Si la fuente no responde, sigue con la última foto buena; solo al arrancar usa la copia local de la fuente. Descarta las organizaciones con base inexistente y, si hay un `TenantIdRange` configurado y el catálogo no viene de la central, las que estén fuera de él. |
| `ICatalogSync` y `MapCatalogSync()` | Sincroniza el catálogo en el momento, sin esperar al siguiente refresco: `POST /catalog/sync`. |
| `IConnectionStringProvider` | Convierte (base, escritura o lectura) en una cadena de conexión. El catálogo guarda el **nombre** de la cadena; la cadena con contraseña vive en la configuración o en el gestor de secretos. |
| `TenantConnectionInterceptor` | Interceptor de EF Core. Antes de abrir, apunta la conexión a la base de la organización. Después de abrir, fija `app.tenant_id` para RLS. |
| `ITenantConnections` | Lo mismo para código sin EF Core (Dapper, Npgsql): entrega la conexión abierta y lista. |
| `IFeatureFlags` | Evalúa flags en memoria. Orden: apagado de emergencia → excepción por organización → nivel o plan → porcentaje → valor por defecto. |
| `ITenantScopeFactory` | Para trabajos en segundo plano: crea un scope nuevo con la organización que el trabajo capturó. |
| `MapTenantContext()` | Expone `GET /me/context` con organización, nivel, plan, apiUrl y flags evaluados, para el frontend. |
| `MapCatalogEndpoint()` | En la central: sirve a cada ambiente de nivel 3 el catálogo de su celda, según el claim `cell_id` de su token, con los flags que le corresponden. Protegido por la política `multitenancy.catalog-reader`. |
| Políticas `multitenancy.catalog-reader` y `multitenancy.catalog-sync` | Quién puede bajar el catálogo (credencial de despliegue) y quién puede forzar una sincronización (operador). Un token con `tenant_id` nunca califica. |
| `MapTenantHealthChecks()` | `/health/live` (el proceso está vivo) y `/health/ready` (incluye el chequeo `tenant-catalog`: *Unhealthy* mientras no haya catálogo). |
| `ConnectionStringGuard` | Rechaza `Multiplexing` y `No Reset On Close`: comparten o no reinician la sesión donde vive `app.tenant_id`. |
| `CellId` | La celda que atiende el despliegue. Una organización de otra celda recibe 421 con la `apiUrl` a la que debe ir. |

## Flujo de un request

```mermaid
sequenceDiagram
    participant F as Frontend
    participant A as Autenticación (JWT)
    participant M as TenantMiddleware
    participant E as Endpoint
    participant I as Interceptor EF
    participant B as Base de negocio
    F->>A: request con token
    A->>M: usuario autenticado (claim tenant_id)
    M->>M: busca la organización en el catálogo (memoria)
    alt no existe o suspendida
        M-->>F: 403
    else vive en otra celda (CellId)
        M-->>F: 421 + apiUrl de su despliegue
    else migrando y escritura
        M-->>F: 423
    else activa
        M->>E: TenantContext lleno
        E->>E: flags.IsEnabled(...) en memoria
        E->>I: consulta con EF Core
        I->>B: abre en la base de la organización + set_config('app.tenant_id')
        B-->>E: solo filas de la organización (RLS)
        E-->>F: respuesta
    end
```

## Tres capas de aislamiento

1. **El token.** La organización solo sale del token firmado. Nunca del body, la URL ni un header.
2. **El filtro de EF Core.** Cada entidad de negocio tiene un filtro global por `TenantId`, y `SaveChanges` asigna la organización desde el contexto.
3. **RLS en PostgreSQL.** Cada tabla de negocio tiene una política `tenant_id = sec.current_tenant()` forzada, y la aplicación entra con un rol sin `BYPASSRLS`. Aunque una consulta olvide el filtro, la base no devuelve filas de otra organización.

Si algo abre una conexión sin organización, `app.tenant_id` queda vacío y RLS no devuelve nada: falla cerrado.

## El catálogo en memoria

- Se carga completo al arrancar, en una transacción de solo lectura, para que organizaciones, bases y flags salgan de la misma foto.
- Cada `RefreshIntervalSeconds` (10 por defecto) se consulta solo `catalog.version`, que sube con cada cambio gracias a un trigger. Recargar solo cuando cambió mantiene la consulta barata.
- La foto es inmutable y se reemplaza entera: un request nunca ve una mezcla de reglas viejas y nuevas.
- Si la API arranca sin poder leer el catálogo, nadie entra (403) y todos los flags quedan apagados hasta que responda. Es el comportamiento seguro.

## Conexiones y réplica

- `GET` y `HEAD` usan la réplica de lectura; el resto, la base de escritura.
- `[UsePrimary]` en un endpoint fuerza escritura (por ejemplo, un GET que debe leer lo recién escrito). `[UseReadReplica]` fuerza la réplica.
- Fuera de un request (trabajos en segundo plano) siempre se usa escritura.
- `app.tenant_id` se fija con `set_config(..., false)` a nivel de sesión, y **en cada apertura**, también en vacío cuando no hay organización. Así una conexión que vuelve al pool nunca hereda la organización de otro request.
