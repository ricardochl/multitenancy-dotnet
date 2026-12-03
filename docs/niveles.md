# Niveles de aislamiento

Hay cuatro niveles. En todos corre **el mismo código, el mismo paquete y el mismo esquema de base**, con RLS. Lo que cambia es dónde vive la organización y quién opera la infraestructura.

| Nivel | `TenantTier` | Qué tiene | Quién opera la infraestructura | Fuente del catálogo |
| --- | --- | --- | --- | --- |
| 1 | `Shared` | Todo compartido. RLS separa los datos de cada organización. | Nosotros | Base de catálogo |
| 2 | `DedicatedDatabase` | Infraestructura compartida, base de negocio propia. | Nosotros | Base de catálogo |
| 3 | `DedicatedInfrastructure` | API, workers y bases propias en una infraestructura aparte. | Nosotros | Catálogo central por endpoint, con copia local |
| 4 | `CustomerHosted` | Igual que el nivel 3, pero en la infraestructura del cliente. | **El cliente** | Configuración |

Guías de despliegue de cada nivel: [implementacion](implementacion/README.md). Cómo se asignan los ids de organización: [ids-de-organizacion.md](ids-de-organizacion.md).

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

La fuente de verdad del catálogo es la **central**: ahí se suspende una organización o se enciende un flag. La API del ambiente lee de la central solo lo de su celda y guarda una copia local para seguir funcionando si la central no responde. Ver [niveles-y-catalogo.md](niveles-y-catalogo.md).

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

### Cómo se distribuye

No hay un build aparte. El cliente de nivel 4 recibe **la misma imagen** que corre en la infraestructura compartida y en los ambientes de nivel 3. Lo que cambia es quién la despliega y con qué configuración.

**Qué se entrega en cada versión**

| Pieza | Qué es | Cómo la recibe |
| --- | --- | --- |
| Imagen de la API | La misma imagen Docker, con etiqueta de versión (`api:2.14.0`) | Registro privado con acceso de solo lectura para el cliente (ECR compartido entre cuentas, GitHub Container Registry u otro) |
| Migrador de base | Los scripts de `db/business/` en orden, más una herramienta que los aplica (`db-migrator:2.14.0`) | El mismo registro |
| Plantilla de configuración | Sección `MultiTenancy` con su catálogo, y los nombres de los secretos que debe crear | En el paquete de la versión |
| Notas de la versión | Cambios, migraciones que trae, flags nuevos y desde qué versión se puede actualizar | En el paquete de la versión |

**Frontend**

- **App móvil y POS de escritorio:** el mismo instalador. Con el descubrimiento por correo en el login, la app sabe a qué API ir.
- **Backoffice web:** el mismo build estático. La URL de la API se lee en tiempo de ejecución (un `config.json` o el descubrimiento por correo), nunca queda fija en el build. Así el cliente lo sirve desde su infraestructura sin recompilar.

**Cómo actualiza el cliente**

1. Publicamos la versión en el registro, con sus notas.
2. El cliente corre el migrador contra su base.
3. El cliente despliega la nueva imagen.
4. Si la versión trae flags nuevos, los agrega a su configuración. Si no lo hace, quedan apagados: un flag desconocido es `false`.

**Comparado con el nivel 3**

| | Nivel 3 | Nivel 4 |
| --- | --- | --- |
| Imagen | La misma | La misma |
| Quién despliega | Nuestro pipeline, junto con todos | El cliente, cuando decide |
| Migraciones | Nuestro pipeline | El cliente, con el migrador |
| Catálogo y flags | Central, con copia local | Su configuración |
| Versión | Siempre la última | Puede ir atrasada |

**Lo que hay que acordar con cada cliente de nivel 4**

- **Ventana de soporte:** cuántas versiones hacia atrás se soportan (por ejemplo, las últimas 3).
- **Acceso al registro:** una credencial o rol de solo lectura por cliente, que se revoca si termina el contrato.
- **Firma de las imágenes**, para que el cliente verifique que vienen de nosotros.
- **Qué información comparte** para soporte: logs, versión que corre, métricas.

## Mover una organización de nivel

Subir del 1 al 2 (o bajar) es un cambio en el catálogo más una copia de datos:

1. `catalog.set_tenant_status(id, 'migrating')`: la organización queda en solo lectura (las escrituras reciben 423).
2. Copiar sus filas (`where tenant_id = id`) a la base destino, en orden de llaves foráneas.
3. Verificar conteos y sumas por tabla.
4. Cambiar su `database_id` en `catalog.tenants` y volver a `active`.
5. Después de unos días, borrar sus filas de la base de origen.

Pasar al nivel 3 o 4 implica además un despliegue nuevo y, en el nivel 4, entregar la operación al cliente.
