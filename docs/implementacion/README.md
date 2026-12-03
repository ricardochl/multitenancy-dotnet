# Implementación por nivel

Una guía por nivel, en el orden en que se despliega cada uno. En todos corre el mismo código y el mismo esquema; cambia la fuente del catálogo, de dónde salen los ids de organización y quién opera.

| Nivel | Guía | Fuente del catálogo | Ids de organización (`IdAllocator:Mode`) |
| --- | --- | --- | --- |
| 1 | [Compartido](nivel-1-compartido.md) | `Database` | `CatalogSequence` |
| 2 | [Base dedicada](nivel-2-base-dedicada.md) | `Database` | `CatalogSequence` |
| 3 | [Infraestructura dedicada](nivel-3-infraestructura-dedicada.md) | `CentralApi` | `CentralApi` |
| 4 | [Infraestructura del cliente](nivel-4-infraestructura-del-cliente.md) | `Configuration` | `LocalPool` |

Antes de empezar: [IDs de organización](../ids-de-organizacion.md) y [Seguridad](../seguridad.md).

## Lo que es igual en todos los niveles

- `AddMultiTenancy`, `UseMultiTenancy` y `MapTenantContext` (ver [Uso en una API](../uso-en-una-api.md)).
- Esquema de la base de negocio: `db/business/*.sql`, con RLS y `app_business` sin `BYPASSRLS`.
- Cada despliegue acepta solo tokens emitidos para su audiencia, y `MaxTokenLifetimeMinutes` limita la vida del token.
- `/health/live` y `/health/ready` (ver [Seguridad](../seguridad.md)).
- Crear una organización pide el id a `ITenantIdAllocator`; nunca lo genera la base.

## Lo que cambia

| | Nivel 1 | Nivel 2 | Nivel 3 | Nivel 4 |
| --- | --- | --- | --- | --- |
| Quién opera | Yalo | Yalo | Yalo | El cliente |
| API y workers | Compartidos | Compartidos | Propios | Propios, en el cliente |
| Base de negocio | Compartida | Propia | Propia | Propia, en el cliente |
| Catálogo | Base central | Base central | Copia de su celda, descargada | Configuración local |
| Llama a la central | No es necesario (es la central) | No es necesario | Sí: catálogo, alta de organizaciones | Opcional: renovar la reserva de ids |
| Si la central cae | Todo cae con ella | Todo cae con ella | Sigue con el catálogo en memoria (y al reiniciar usa la copia local); no crea organizaciones | Sigue; crea organizaciones con la reserva que quede |
