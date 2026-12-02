# Autenticación y accesos

Hay cuatro tipos de acceso, cada uno con su propia credencial:

| Quién | A qué | Con qué credencial | Qué decide |
| --- | --- | --- | --- |
| **Usuario** (app, POS, backoffice) | La API de su organización | Token del login con el claim `tenant_id` | De qué organización es cada request |
| **Despliegue de nivel 3** | El catálogo central (`GET /catalog`) | Token del ambiente con `cell_id` y `scope: catalog:read`, sin `tenant_id` | Qué parte del catálogo puede bajar |
| **Operador** | Sincronizar el catálogo (`POST /catalog/sync`) | Token con `scope: catalog:sync`, sin `tenant_id` | Quién puede forzar una sincronización |
| **API** | Su base de negocio y la base del catálogo | Usuario y contraseña de base (o IAM) | Qué filas ve (RLS) |

La librería **no autentica**: eso lo hace la API con `AddAuthentication().AddJwtBearer(...)`. La librería toma lo que la autenticación ya validó y decide la organización, la base y los flags.

## 1. Usuarios

### Qué trae el token

```json
{
  "sub": "user-123",
  "tenant_id": "5617",
  "branch_id": "3",
  "exp": 1767312000
}
```

| Claim | Para qué | Opción para cambiar el nombre |
| --- | --- | --- |
| `tenant_id` | La organización. **Es lo único que decide el aislamiento.** | `MultiTenancy:Claims:TenantId` |
| `sub` | El usuario; va a `app.user_id` para la auditoría | `MultiTenancy:Claims:UserId` |
| `branch_id` | La sucursal o establecimiento, opcional | `MultiTenancy:Claims:BranchId` |

Si el login existente usa otros nombres (por ejemplo `CodOrganizacion`), no hace falta cambiar el login: se cambian los nombres en la configuración.

En la API, `MapInboundClaims = false` para que .NET no renombre los claims, y **emisor, audiencia y vigencia siempre validados**:

```csharp
builder.Services.AddAuthentication().AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.Authority = "https://login.example.com";        // o la clave de firma, según el emisor
    o.TokenValidationParameters.ValidateIssuer = true;
    o.TokenValidationParameters.ValidateAudience = true;
    o.TokenValidationParameters.ValidAudience = "pos-api-central";   // distinta en cada despliegue
    o.TokenValidationParameters.ValidateLifetime = true;
});
```

### Una audiencia por despliegue

Cada despliegue acepta solo los tokens emitidos **para él** (`aud`). Un token de la API central no sirve en el ambiente de nivel 3, aunque la firma sea válida: el catálogo ya lo frenaba por organización, y la audiencia lo frena antes, por despliegue. El login, que sabe en qué despliegue vive cada organización, pone la audiencia que corresponde.

Cuando la API central responde 421 a una organización de otro despliegue, la app vuelve al login para pedir un token con la audiencia de ese despliegue (el ejemplo lo hace en `Auth.reissueFor`).

### Vida corta

Un JWT no se puede revocar. Mientras viva, la firma es válida; lo que lo corta es que la organización esté suspendida en el catálogo. Para acotar la ventana, el login emite tokens de 60 minutos o menos con renovación, y la API lo exige con `MultiTenancy:MaxTokenLifetimeMinutes`. Ver [seguridad.md](seguridad.md).

### Qué hace la librería con el token

```mermaid
flowchart TD
    A[Request con token] --> B{¿Autenticado y con tenant_id?}
    B -- no --> Z[Pasa sin organización<br/>rutas anónimas]
    B -- sí --> L{¿Vive más de MaxTokenLifetimeMinutes?}
    L -- sí --> E401[401]
    L -- no --> C{¿Está en el catálogo con su base?}
    C -- no --> E403a[403 Unknown tenant o sin base]
    C -- sí --> D{¿Su base es de otra celda?}
    D -- sí --> E421[421 + apiUrl de su despliegue]
    D -- no --> F{¿Suspendida?}
    F -- sí --> E403b[403 Tenant suspended]
    F -- no --> G{¿Migrando y el request escribe?}
    G -- sí --> E423[423 Read only]
    G -- no --> OK[TenantContext lleno → endpoint]
```

Reglas:

- **La organización solo sale del token.** Nunca del body, la URL ni un header. Un usuario no puede pedir datos de otra organización cambiando un parámetro.
- **El token no basta:** la organización además debe existir en el catálogo y estar activa. Suspender una organización corta el acceso aunque sus tokens no hayan vencido.
- **Usuarios con varias organizaciones:** el token lleva una sola `tenant_id`. Cambiar de organización es pedir otro token al login para la otra.

### A qué API va cada usuario

Las organizaciones de nivel 3 y 4 viven en otra API. La app lo descubre de dos formas:

1. **En el login:** el usuario escribe su correo y el login responde la `apiUrl` que le toca antes de pedir la contraseña.
2. **Por la API central:** si un token de una organización de otra celda llega a la API compartida, la respuesta es **421** con la `apiUrl` correcta, y la app cambia a esa API (`samples/web/src/app/core/feature-flags.ts`).

### Quién firma los tokens

| Nivel | Emisor | Cómo valida la API |
| --- | --- | --- |
| 1 y 2 | Login central | Con la clave pública del login central |
| 3 | Login central | Con la **misma clave pública** del login central. No hace falta compartir ningún secreto con el ambiente |
| 4 | Login central, o el del cliente si tiene uno propio | Con la clave pública del emisor que se acuerde. Si el cliente quiere no depender de nosotros, usa su propio emisor |

Por eso se recomienda firmar con **claves asimétricas** (RS256 o ES256) y publicar las claves públicas (JWKS): cada API valida los tokens sin tener la clave privada. El ejemplo usa una clave simétrica (HS256) para que corra sin un login real; en producción, no.

## 2. Despliegues de nivel 3 → catálogo central

La API de un ambiente de nivel 3 baja su parte del catálogo de la central (`GET /catalog`, `GET /catalog/version`).

### La credencial

Un token emitido para el ambiente, no para una persona:

```json
{ "sub": "deployment-bodega", "cell_id": "bodega", "scope": "catalog:read", "exp": 1798848000 }
```

Una credencial de despliegue **nunca lleva `tenant_id`**: si lo lleva, es un token de usuario y la central lo rechaza.

- Va en el gestor de secretos del ambiente como `MultiTenancy__CentralApi__AccessToken`.
- **El `cell_id` del token decide qué se descarga.** La URL no tiene parámetros de celda, así que un ambiente no puede pedir la de otro.
- Si se compromete, se emite otro y se revoca el anterior; el daño se limita a la lista de organizaciones y flags de esa celda. No incluye contraseñas: el catálogo solo guarda nombres de conexiones.

### Del lado de la central

```csharp
app.MapCatalogEndpoint();
```

La política `multitenancy.catalog-reader` ya viene con la librería: exige `cell_id`, el alcance `catalog:read` y la ausencia de `tenant_id`. Los nombres de los claims y de los alcances se cambian en `MultiTenancy:Endpoints`.

En producción conviene un emisor de credenciales de servicio aparte del login de usuarios (client credentials de OAuth), con vencimiento y rotación.

## 3. Operadores → sincronización

`POST /catalog/sync` fuerza la sincronización de un despliegue. Debe quedar solo para el equipo:

```csharp
app.MapCatalogSync();
```

La política `multitenancy.catalog-sync` ya viene con la librería: exige el alcance `catalog:sync` y la ausencia de `tenant_id`. Un usuario de una organización no puede forzar una sincronización. Si se necesita algo más estricto, se agrega `.RequireAuthorization("mi-politica")` o se reemplaza con `MapCatalogSync(policy: "mi-politica")`.

## 4. La API → sus bases de datos

### Contraseñas: nunca en el catálogo

```
catalog.databases                       Gestor de secretos del ambiente
┌──────────────┬──────────────────┐     ┌─────────────────────────────────────────┐
│ database_id  │ write_connection │     │ ConnectionStrings:Business =            │
│ bodega_main  │ Business         │ ──► │   Host=...;Username=app_business;       │
└──────────────┴──────────────────┘     │   Password=************                 │
                                        └─────────────────────────────────────────┘
```

- El catálogo guarda el **nombre** de la cadena (`Business`).
- La cadena con la contraseña vive en el gestor de secretos **del ambiente donde corre la API**.
- Cada ambiente usa los mismos nombres con sus propias credenciales. Rotar una contraseña no toca el catálogo.

| Nivel | Quién crea la credencial de la base | Dónde vive |
| --- | --- | --- |
| 1 y 2 | Nosotros | Nuestro gestor de secretos |
| 3 | Nosotros, con el Terraform del ambiente | Gestor de secretos de la cuenta del cliente |
| 4 | El cliente | Su infraestructura. Nosotros no la conocemos |

### Roles de base

| Rol | Base | Permisos | Por qué así |
| --- | --- | --- | --- |
| `app_business` | Negocio | `select`, `insert`, `update`, `delete` en las tablas de negocio | **Sin `BYPASSRLS` y sin ser dueño de las tablas**: RLS no aplica al dueño ni a quien puede saltárselo |
| Dueño de las tablas | Negocio | Todo | Solo para las migraciones, nunca para la API |
| `catalog_reader` | Catálogo | Solo lectura | La API central lee el catálogo; no puede cambiarlo |
| Rol administrativo | Catálogo | Funciones `set_tenant_status` y `flag_*` | Para quien administra organizaciones y flags; cada cambio queda en `audit_log` |

### Lo que hace la librería en cada conexión

```sql
select set_config('app.tenant_id', '5617', false),
       set_config('app.user_id',  'user-123', false);
```

- `app.tenant_id` lo usa RLS: sin ese valor, la base no devuelve filas.
- `app.user_id` lo usa la auditoría.
- Se fija en **cada** apertura, también en vacío cuando no hay organización, para que una conexión reutilizada del pool nunca herede la organización de otro request.
- Es un valor de **sesión**, así que la conexión física no se puede compartir entre requests sin reiniciarse. La librería rechaza `Multiplexing=true` y `No Reset On Close=true` en la cadena de conexión, y no se debe poner PgBouncer en modo *transaction* delante de la base. Ver [seguridad.md](seguridad.md).

### Sin contraseña: autenticación IAM (recomendado en AWS)

Aurora PostgreSQL acepta tokens temporales de IAM en lugar de contraseñas fijas. La API los pide con el rol de su contenedor y duran 15 minutos. No hay contraseña que guardar, rotar o filtrar. La librería todavía no lo trae integrado; se puede agregar con el proveedor de contraseñas periódico de Npgsql sin cambiar el catálogo.

## Resumen por nivel

| | Nivel 1 y 2 | Nivel 3 | Nivel 4 |
| --- | --- | --- | --- |
| Token de usuario | Login central | Login central (la API valida con su clave pública) | Login central o el del cliente |
| Cómo llega la app a su API | `apiUrl` del login | `apiUrl` del login o 421 de la central | `apiUrl` del login |
| Acceso al catálogo | `catalog_reader` a la base central | Token del ambiente con `cell_id` | No usa el central |
| Credencial de la base de negocio | Nuestro gestor de secretos | Gestor de secretos de su cuenta | Del cliente |
| Sincronización manual | `/catalog/sync` con rol de operador | `/catalog/sync` con rol de operador | No aplica (configuración) |
