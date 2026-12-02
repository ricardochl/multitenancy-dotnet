# Niveles de aislamiento

Hay cuatro niveles. En todos corre **el mismo código, el mismo paquete y el mismo esquema de base**, con RLS. Lo que cambia es dónde vive la organización y quién opera la infraestructura.

| Nivel | `TenantTier` | Qué tiene | Quién opera la infraestructura | Fuente del catálogo |
| --- | --- | --- | --- | --- |
| 1 | `Shared` | Todo compartido. RLS separa los datos de cada organización. | Nosotros | Base de catálogo |
| 2 | `DedicatedDatabase` | Infraestructura compartida, base de negocio propia. | Nosotros | Base de catálogo |
| 3 | `DedicatedInfrastructure` | API, workers y bases propias en una infraestructura aparte. | Nosotros | Base de catálogo (central o propia) |
| 4 | `CustomerHosted` | Igual que el nivel 3, pero en la infraestructura del cliente. | **El cliente** | Configuración |

## Nivel 1 · Compartido

La mayoría de las organizaciones. Todas en la base compartida, separadas por `tenant_id` y RLS.

```sql
insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
values (5617, 'Fogon Grill', 1, 'shared', 'pro');
```

## Nivel 2 · Base dedicada

Una organización grande o que necesita respaldos propios. Usa la misma API, pero su base es otra. Para la aplicación es transparente: el catálogo dice qué base usar.

```sql
insert into catalog.databases values ('dedicated_7001', 'central', 'Restaurant Group', 'BusinessDedicated7001', null);
insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
values (7001, 'Restaurant Group', 2, 'dedicated_7001', 'pro');
```

La cadena `ConnectionStrings:BusinessDedicated7001` se agrega al gestor de secretos.

## Nivel 3 · Infraestructura dedicada

Un cliente grande, por ejemplo un grupo con varios negocios y muchas sucursales, con su propia API y sus propias bases. Nosotros lo operamos y recibe las mismas versiones que todos.

Por dentro funciona como un nivel 1 propio del cliente: cada negocio del grupo es una organización y RLS los separa.

Para el catálogo hay dos opciones; las dos usan `ITenantCatalog`, así que el código no cambia:
- **Base de catálogo propia** en su infraestructura, sincronizada desde la central.
- **Configuración**, igual que el nivel 4, si no se quiere depender de la central.

## Nivel 4 · Operado por el cliente

Es el mismo nivel 3, pero **la infraestructura la opera el cliente**: sus servidores, su base, sus despliegues. Nosotros entregamos el software.

### Cómo se configura

`CatalogSource = Configuration`. El catálogo sale de la sección `MultiTenancy:Catalog`, no de una base central:

```json
{
  "MultiTenancy": {
    "CatalogSource": "Configuration",
    "Catalog": {
      "ApiUrl": "https://api.cliente.com",
      "Databases": [ { "DatabaseId": "main", "WriteConnectionName": "Business" } ],
      "Tenants": [
        { "TenantId": 8001, "Name": "Downtown Branch", "DatabaseId": "main", "Plan": "pro" },
        { "TenantId": 8002, "Name": "Airport Branch",  "DatabaseId": "main", "Plan": "pro" }
      ],
      "FeatureFlags": [
        { "Key": "new_cash_close", "DefaultOn": true, "Overrides": { "8002": false } }
      ]
    }
  }
}
```

- `Tier` es `CustomerHosted` por defecto en esta fuente.
- Si la configuración se recarga (por ejemplo, `reloadOnChange` o un gestor de configuración), el cambio llega en el siguiente refresco, sin reiniciar.
- Las bases del cliente usan **el mismo script de esquema** (`db/business/`), con RLS y el rol `app_business`.

### Qué cambia para nosotros

| Tema | Niveles 1 a 3 | Nivel 4 |
| --- | --- | --- |
| Despliegues | Nosotros, todos a la vez | El cliente decide cuándo actualiza |
| Versión que corre | Siempre la última | Puede ir atrasada |
| Migraciones de base | Nuestro pipeline | El cliente las aplica con los scripts que entregamos |
| Feature flags | Los manejamos en el catálogo central | El cliente los maneja en su configuración, o se entregan con cada versión |
| Datos | Los custodiamos | Los custodia el cliente |
| Monitoreo y respaldos | Nuestros | Del cliente |
| Soporte | Acceso directo | Sin acceso a su infraestructura; diagnóstico con logs que el cliente comparte |

### Qué hay que cuidar

- **Compatibilidad hacia atrás.** Como un cliente de nivel 4 puede quedarse en una versión vieja, los scripts de base deben poder aplicarse en orden desde cualquier versión publicada, y cada versión debe documentar qué scripts trae.
- **Ventana de soporte.** Conviene acordar cuántas versiones hacia atrás se soportan.
- **Sin dependencias de la central.** En nivel 4 nada debe llamar a servicios centrales para funcionar: catálogo y flags salen de su configuración.
- **Paquete de entrega.** Imagen de la API, scripts de base en orden, plantilla de configuración y guía de instalación.

## Mover una organización de nivel

Subir del 1 al 2 (o bajar) es un cambio en el catálogo más una copia de datos:

1. `catalog.set_tenant_status(id, 'migrating')`: la organización queda en solo lectura (las escrituras reciben 423).
2. Copiar sus filas (`where tenant_id = id`) a la base destino, en orden de llaves foráneas.
3. Verificar conteos y sumas por tabla.
4. Cambiar su `database_id` en `catalog.tenants` y volver a `active`.
5. Después de unos días, borrar sus filas de la base de origen.

Pasar al nivel 3 o 4 implica además un despliegue nuevo y, en el nivel 4, entregar la operación al cliente.
