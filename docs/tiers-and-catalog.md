# Cómo usa cada nivel la librería y el catálogo central

Todos los niveles usan **la misma librería y la misma imagen de la API**. Lo que cambia es:

- de dónde lee la API su catálogo (organizaciones, bases y flags);
- a qué bases se conecta;
- qué sabe de ella el catálogo central.

## El catálogo central cumple dos funciones

1. **Fuente de reglas.** Las APIs de los niveles 1, 2 y 3 leen de ahí sus organizaciones, bases y flags. Es donde se suspende una organización o se enciende un flag.
2. **Directorio de todas las organizaciones.** Tiene una fila por cada organización de cualquier nivel, con su celda y la `api_url` de esa celda. Sirve para:
   - **el login:** "este correo va a `https://api.cliente.com`";
   - **IDs únicos:** ninguna organización repite id, viva donde viva;
   - **inventario:** cuántos clientes hay en cada nivel y dónde está cada uno.

El catálogo central **nunca** se conecta a la base de un cliente dedicado. Solo guarda dónde está.

## Resumen

| Nivel | Dónde corre la API | `CatalogSource` | Fuente de verdad del catálogo | Bases a las que se conecta | En el catálogo central |
| --- | --- | --- | --- | --- | --- |
| 1 · Compartido | Infraestructura compartida | `Database` | Central | La compartida | Organización completa |
| 2 · Base dedicada | Infraestructura compartida | `Database` | Central | Su base dedicada | Organización completa |
| 3 · Infraestructura dedicada | Su infraestructura, operada por nosotros | `CentralApi` | Central, con copia local | Solo las de su ambiente | Organización completa, con su celda |
| 4 · Operado por el cliente | Infraestructura del cliente | `Configuration` | Configuración del cliente | Solo las de su ambiente | Solo como directorio (opcional) |

```mermaid
flowchart TB
    subgraph Central["Infraestructura compartida"]
        CAT[(Catálogo central)]
        API1[API · niveles 1 y 2]
        API1 -- "lee directo" --> CAT
        API1 --> SH[(Base compartida)]
        API1 --> D2[(Bases de nivel 2)]
        EP[Endpoint de catálogo por celda]
        EP --> CAT
    end
    subgraph N3["Infraestructura dedicada · nivel 3"]
        API3[API · misma imagen] --> B3[(Su base)]
        API3 --> COPY3[Copia local del catálogo]
    end
    subgraph N4["Infraestructura del cliente · nivel 4"]
        API4[API · misma imagen] --> B4[(Su base)]
        API4 --> CFG4[Su configuración]
    end
    API3 -- "cada 10 s: solo su celda" --> EP
    APP[App / POS / backoffice] -- "login: ¿a qué API voy?" --> CAT
    APP --> API1
    APP --> API3
    APP --> API4
```

## Nivel 1 · Compartido

**Configuración de la API compartida:**

```json
{
  "MultiTenancy": { "CatalogSource": "Database", "CatalogConnectionName": "Catalog", "CellId": "central" },
  "ConnectionStrings": {
    "Catalog": "Host=catalogo...;Database=catalog;Username=catalog_reader;Password=...",
    "BusinessShared": "Host=...;Database=business_shared;Username=app_business;Password=..."
  }
}
```

**En el catálogo central:**

```sql
insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
values (5617, 'Fogon Grill', 1, 'shared', 'pro');
```

**Qué pasa en un request:** la API compartida lee el catálogo central (en memoria, refrescado cada 10 s), ve que 5617 vive en `shared` y se conecta a la base compartida con `app.tenant_id = 5617`. RLS filtra.

**Si el catálogo central se cae:** la API sigue con la última foto en memoria. Solo no se pueden aplicar cambios.

**`CellId = "central"`:** la API compartida solo atiende organizaciones cuya base está en la celda `central`. Si llega un token de una organización de nivel 3, responde **421** con la `apiUrl` de su ambiente, y la app cambia a esa API.

**El endpoint para los ambientes de nivel 3** también vive aquí:

```csharp
app.MapCatalogEndpoint();   // GET /catalog y /catalog/version
```

Sirve el catálogo de **una** celda: la que trae el claim `cell_id` del token del ambiente, nunca un parámetro de la URL. Sale de la memoria de la API, sin consultar la base.

## Nivel 2 · Base dedicada

Misma API y misma configuración que el nivel 1, más la cadena de la base dedicada:

```json
"ConnectionStrings": {
  "BusinessDedicated7001": "Host=...;Database=business_dedicated_7001;Username=app_business;Password=..."
}
```

**En el catálogo central:**

```sql
insert into catalog.databases values ('dedicated_7001', 'central', 'Restaurant Group', 'BusinessDedicated7001', null);
insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
values (7001, 'Restaurant Group', 2, 'dedicated_7001', 'pro');
```

**Qué pasa en un request:** igual que el nivel 1, pero el catálogo dice que 7001 vive en `dedicated_7001`, y la librería abre esa base. El código de la API no sabe la diferencia.

## Nivel 3 · Infraestructura dedicada (operada por nosotros)

Un cliente grande con su propia API y sus propias bases, en una cuenta aparte que nosotros operamos. Recibe las mismas versiones que todos, desplegadas por nuestro pipeline.

**En el catálogo central** se registra todo, con una celda propia:

```sql
insert into catalog.cells values ('bodega', 'Infraestructura dedicada de la cadena de bodegas', 'https://api.bodega.example');
insert into catalog.databases values ('bodega_main', 'bodega', 'Base principal', 'Business', null);
insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values
    (6001, 'Bodega Centro', 3, 'bodega_main', 'pro'),
    (6002, 'Bodega Norte',  3, 'bodega_main', 'pro');
```

**Configuración de la API del ambiente:**

```json
{
  "MultiTenancy": {
    "CatalogSource": "CentralApi",
    "CellId": "bodega",
    "RefreshIntervalSeconds": 86400,
    "CentralApi": {
      "Url": "https://api.central.example/catalog",
      "SnapshotPath": "/var/lib/api/catalog-snapshot.json",
      "TimeoutSeconds": 5
    }
  },
  "ConnectionStrings": {
    "Business": "Host=...;Database=business;Username=app_business;Password=..."
  }
}
```

La credencial del ambiente va aparte, en su gestor de secretos, como `MultiTenancy__CentralApi__AccessToken`. Es un token con `cell_id = bodega` y `scope = catalog:read`, sin `tenant_id`, firmado por la central.

**Cómo funciona:**

1. Una vez al día (`RefreshIntervalSeconds: 86400`), y cada vez que alguien llama a `POST /catalog/sync`, la API pregunta a `GET /catalog/version` si cambió la versión.
2. Si cambió, baja `GET /catalog`: solo las bases de `bodega`, sus organizaciones, **los flags que están encendidos para alguna de ellas** y las excepciones de sus organizaciones. Nunca ve a otros clientes, ni el nombre de una función que todavía no les llega. Un flag que no se envía se evalúa como apagado, igual que uno apagado.
3. Lo pone en memoria y lo escribe en `SnapshotPath`: primero en un archivo temporal y después lo mueve, para que un corte nunca deje una copia a medias.
4. Solo tiene la cadena de **su** base. No puede conectarse a ninguna otra.

### La copia local

Hay **un solo catálogo: el central**. La copia local no es otro catálogo: es la última respuesta de la central guardada en un archivo. Nadie la edita ni la administra.

**Existe solo por si la central no responde**, y solo se usa cuando la API arranca y la central no contesta:

| Situación | ¿Se usa la copia? |
| --- | --- |
| Todo funciona normal | No. La API trabaja con el catálogo en memoria; en cada sincronización solo reescribe el archivo |
| La central se cae y la API sigue corriendo | No. Sigue con lo que tiene en memoria |
| La central se cae y la API se reinicia (despliegue, autoescalado, falla del contenedor) | **Sí.** Carga la copia y arranca normal |
| La central vuelve | Deja de usarse. En la siguiente sincronización baja todo de la central y reescribe la copia |

Mientras la central esté caída, el ambiente sigue atendiendo; solo no recibe cambios (suspensiones, flags) hasta que vuelva. Una sincronización forzada en ese momento responde **503**: no "recarga" la copia vieja haciéndose pasar por una actualización.

- Si se borra el archivo, no pasa nada: la siguiente sincronización lo vuelve a crear.
- `SnapshotPath` debe estar en un volumen que sobreviva a los reinicios del contenedor (por ejemplo, EFS).
- Si `SnapshotPath` se deja vacío, no hay copia: el ambiente funciona igual, pero no puede arrancar mientras la central esté caída.

**Health checks:** `app.MapTenantHealthChecks()` expone `/health/live` (el proceso está vivo, no revisa nada) y `/health/ready` (responde *Unhealthy* mientras no haya catálogo cargado). El balanceador usa `/ready`, para que una instancia nueva no reciba tráfico antes de conocer a sus organizaciones; el orquestador usa `/live`, para que una caída de la central no provoque reinicios en bucle.

**Administración:** suspender una de sus organizaciones o encender un flag se hace en el catálogo central, igual que para el nivel 1. Llega al ambiente en la siguiente sincronización: la diaria, o antes si se llama a `/catalog/sync`.

### Sincronizar cuando queramos

Como una infraestructura dedicada cambia poco, se sincroniza una vez al día. Para lo urgente (apagar un flag que está fallando, suspender una organización) se fuerza la sincronización:

```bash
# $TOKEN_OPERADOR: token con scope catalog:sync y sin tenant_id
curl -X POST https://api.bodega.example/catalog/sync -H "Authorization: Bearer $TOKEN_OPERADOR"
```

```json
{ "previousVersion": 41, "version": 42, "reloaded": true, "error": null }
```

- Si la versión no cambió, no recarga nada (`reloaded: false`).
- `?force=true` recarga aunque la versión sea la misma, por ejemplo para reescribir una copia local dañada.
- Si la central no responde, devuelve **503** y el ambiente sigue con la versión que tenía.
- Si el ambiente tiene varias instancias, hay que llamar a cada una, o llamar una vez por instancia desde el pipeline. Cada instancia tiene su propio catálogo en memoria.
- En la API se habilita con `app.MapCatalogSync()`. Ya viene protegido: solo entra un token de operador (`scope: catalog:sync`, sin `tenant_id`). Para otra política: `app.MapCatalogSync(policy: "mi-politica")`.

El intervalo se puede poner entre 1 segundo y 1 día. Si en algún momento quieren que los cambios lleguen solos más rápido, basta con bajarlo (por ejemplo, a 300 segundos).

## Nivel 4 · Operado por el cliente

El mismo software en la infraestructura del cliente. El cliente despliega, actualiza y guarda sus claves. **No depende de nuestros servicios para funcionar.**

**Configuración de la API del cliente:**

```json
{
  "MultiTenancy": {
    "CatalogSource": "Configuration",
    "Catalog": {
      "ApiUrl": "https://api.grupo.example",
      "Databases": [ { "DatabaseId": "main", "WriteConnectionName": "Business" } ],
      "Tenants": [
        { "TenantId": 8001, "Name": "Downtown Branch", "DatabaseId": "main", "Plan": "pro" },
        { "TenantId": 8002, "Name": "Airport Branch",  "DatabaseId": "main", "Plan": "pro" }
      ],
      "FeatureFlags": [
        { "Key": "new_cash_close", "DefaultOn": true, "Overrides": { "8002": false } }
      ]
    }
  },
  "ConnectionStrings": {
    "Business": "Host=...;Database=business;Username=app_business;Password=..."
  }
}
```

**Cómo funciona:**

- La API lee su catálogo de la configuración y nunca llama a la central.
- Las claves de su base son del cliente y viven en su infraestructura.
- Los flags los maneja el cliente en su configuración, o le entregamos la sección actualizada con cada versión.

**En el catálogo central** (opcional, solo como directorio):

```sql
insert into catalog.cells values ('grupo', 'Operado por el cliente', 'https://api.grupo.example');
insert into catalog.databases values ('grupo_main', 'grupo', 'Base del cliente (no la usamos)', 'Unused', null);
insert into catalog.tenants (tenant_id, name, tier, database_id, plan) values
    (8001, 'Downtown Branch', 4, 'grupo_main', 'pro'),
    (8002, 'Airport Branch',  4, 'grupo_main', 'pro');
```

Hace falta solo si el cliente usa nuestra app con nuestro login, para que el correo lleve a su API, o para reservar sus IDs. Ninguna API nuestra usa esas filas para conectarse.

**Si nuestra infraestructura se cae:** el cliente sigue funcionando. Si usa nuestro login, solo se afectan los usuarios que entran por primera vez en un dispositivo, porque la app recuerda la `apiUrl`.

## Qué se configura dónde

| Tarea | Niveles 1 y 2 | Nivel 3 | Nivel 4 |
| --- | --- | --- | --- |
| Dar de alta una organización | Catálogo central | Catálogo central | Configuración del cliente (más el directorio central, si aplica) |
| Suspender una organización | Catálogo central | Catálogo central (+ `/catalog/sync` si es urgente) | Configuración del cliente |
| Encender o apagar un flag | Catálogo central | Catálogo central (+ `/catalog/sync` si es urgente) | Configuración del cliente |
| Credenciales de la base | Nuestro gestor de secretos | Gestor de secretos de esa cuenta | Infraestructura del cliente |
| Desplegar una versión | Nuestro pipeline | Nuestro pipeline | El cliente |
| Migrar la base | Nuestro pipeline | Nuestro pipeline | El cliente, con el migrador |
