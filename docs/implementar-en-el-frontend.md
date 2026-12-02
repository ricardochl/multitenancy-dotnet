# Implementar en un frontend existente

Guía paso a paso para que una app (web, móvil o escritorio) use `/me/context`, los feature flags y la `apiUrl` de cada organización. Los ejemplos son de Angular 22; el patrón es el mismo en cualquier framework. La referencia está en [frontend.md](frontend.md) y el código completo en `samples/web/`.

## Resumen

| Paso | Qué agrega |
| --- | --- |
| 1 | URL de la API que puede cambiar en tiempo de ejecución |
| 2 | Pedir `/me/context` al iniciar sesión |
| 3 | Servicio de flags |
| 4 | Directiva y guard para mostrar u ocultar |
| 5 | Refrescar los flags |
| 6 | Organizaciones en otra infraestructura (421 y `apiUrl`) |
| 7 | Cambiar de organización |
| 8 | Quitar lo que reemplazan los flags |

## 1. La URL de la API no puede quedar fija

Una organización de nivel 3 o 4 vive en otra API. Si cada llamada arma su URL con una constante del build, la app no puede hablar con otra API.

Un servicio guarda la URL activa:

```ts
@Injectable({ providedIn: 'root' })
export class Api {
  private readonly _baseUrl = signal(environment.apiUrl);
  readonly baseUrl = this._baseUrl.asReadonly();

  url(path: string) { return `${this._baseUrl()}${path}`; }
  use(apiUrl: string) { this._baseUrl.set(apiUrl.replace(/\/$/, '')); }
  reset() { this._baseUrl.set(environment.apiUrl); }
}
```

Si la app ya tiene muchas llamadas con `environment.apiUrl`, no hace falta tocarlas: un interceptor HTTP reemplaza el prefijo.

```ts
export const apiUrlInterceptor: HttpInterceptorFn = (req, next) => {
  const api = inject(Api);
  return req.url.startsWith(environment.apiUrl)
    ? next(req.clone({ url: req.url.replace(environment.apiUrl, api.baseUrl()) }))
    : next(req);
};
```

En una app móvil o de escritorio, la URL activa se guarda en el almacenamiento local de la app (Preferences de Capacitor, configuración de Electron) para recordarla al volver a abrir.

## 2. Pedir `/me/context` al iniciar sesión

Después de obtener el token, una sola llamada trae todo lo que el frontend necesita saber de la organización:

```ts
await auth.signIn(email, password);
await flags.load();                 // GET /me/context
router.navigateByUrl('/home');
```

```json
{ "tenantId": 5617, "name": "Fogon Grill", "tier": 1, "plan": "pro",
  "apiUrl": "https://api.example.com", "flags": { "new_cash_close": true, "ai_chat": true } }
```

El frontend **no** lee la organización ni los flags del token. Usa lo que dice `/me/context`.

## 3. Servicio de flags

```ts
@Injectable({ providedIn: 'root' })
export class FeatureFlags {
  private readonly http = inject(HttpClient);
  private readonly api = inject(Api);
  private readonly _context = signal<TenantContext | null>(null);

  readonly context = this._context.asReadonly();
  readonly flags = computed(() => this._context()?.flags ?? {});

  async load() {
    this._context.set(await firstValueFrom(this.http.get<TenantContext>(this.api.url('/me/context'))));
  }

  isEnabled(key: string) { return this.flags()[key] === true; }   // desconocido = apagado
  clear() { this._context.set(null); }
}
```

Se guarda en memoria, no en `localStorage`: si la página se recarga, se vuelve a pedir.

## 4. Mostrar u ocultar

**En plantillas**, una directiva:

```html
<button *ifFlag="'new_cash_close'">Cerrar caja (nuevo)</button>
@if (!flags.isEnabled('new_cash_close')) {
  <button>Cerrar caja</button>
}
```

**Rutas completas**, un guard:

```ts
{ path: 'ai-chat', component: AiChat, canMatch: [flagGuard('ai_chat')] }
```

**En código:**

```ts
if (this.flags.isEnabled('new_cash_close')) { ... }
```

La implementación de `*ifFlag` y `flagGuard` está en `samples/web/src/app/core/if-flag.ts`.

> Ocultar un botón es experiencia de usuario, no seguridad. El backend siempre vuelve a validar el flag.

## 5. Refrescar los flags

Un flag que se enciende en el catálogo llega a la API en segundos; al frontend, cuando vuelve a pedir `/me/context`:

| Cuándo | Cómo |
| --- | --- |
| Al iniciar sesión | Paso 2 |
| Al cambiar de organización | Paso 7 |
| Cada 5 minutos | `setInterval` en el servicio |
| Al volver a primer plano | Evento `visibilitychange` (web) o `appStateChange` (Capacitor) |

Un POS que queda abierto todo el día se beneficia de los dos últimos.

## 6. Organizaciones en otra infraestructura

Si una organización de nivel 3 entra por la API central, la central responde **421** con la `apiUrl` correcta. El servicio cambia de API y vuelve a preguntar:

```ts
private async fetchContext(): Promise<TenantContext> {
  try {
    return await firstValueFrom(this.http.get<TenantContext>(this.api.url('/me/context')));
  } catch (e) {
    if (e instanceof HttpErrorResponse && e.status === 421 && e.error?.apiUrl) {
      this.api.use(e.error.apiUrl);
      return await firstValueFrom(this.http.get<TenantContext>(this.api.url('/me/context')));
    }
    throw e;
  }
}
```

Cada despliegue acepta solo los tokens emitidos para él. Al cambiar de API, la app pide al login un token para el nuevo despliegue antes de reintentar (el ejemplo lo hace con `auth.reissueFor(apiUrl)`):

```ts
this.api.use(e.error.apiUrl);
await this.auth.reissueFor(e.error.apiUrl);   // token con la audiencia del nuevo despliegue
```

Lo ideal es que el login ya devuelva la `apiUrl` y un token con la audiencia correcta (descubrimiento por correo), y la app los use desde el inicio. El 421 es la red de seguridad.

## 7. Cambiar de organización

Para usuarios con varias organizaciones:

1. Pedir al login un token para la nueva organización.
2. `api.reset()` (o `api.use(apiUrl)` si el login la devuelve).
3. `flags.clear()` y `flags.load()`.
4. Limpiar cualquier dato en caché de la organización anterior: listas, búsquedas, bases locales (SQLite del POS).
5. Volver a la pantalla inicial.

## 8. Quitar lo que reemplazan los flags

- Listas fijas de organizaciones en el `environment` (por ejemplo, quién ve el chat con IA): pasan a ser un flag.
- SDKs de flags de terceros que ya no se usan.
- Lógica que decide funciones por el plan leyendo el token: pasa a ser un flag por plan.

## Al cerrar sesión

```ts
auth.signOut();
api.reset();
flags.clear();
```

## Errores que conviene manejar

| Respuesta | Significado | Qué hacer en la app |
| --- | --- | --- |
| 401 | Token vencido, o con una vida mayor a la que acepta el despliegue | Renovar el token o volver a iniciar sesión |
| 403 | Organización desconocida o suspendida | Cerrar sesión y mostrar un mensaje |
| 421 | La organización vive en otra API | Cambiar a la `apiUrl` de la respuesta y reintentar (paso 6) |
| 423 | Organización en migración: solo lectura | Avisar que por unos minutos no se puede guardar; las consultas siguen |

## Antes de dar por terminado

- [ ] Ninguna llamada usa una URL fija del build; todas pasan por `Api` o por el interceptor.
- [ ] `/me/context` se pide al iniciar sesión y al cambiar de organización.
- [ ] Los flags se refrescan cada 5 minutos y al volver a primer plano.
- [ ] El 421 cambia de API sin intervención del usuario.
- [ ] 403 y 423 muestran un mensaje claro.
- [ ] Al cambiar de organización o cerrar sesión no queda nada de la anterior.
- [ ] No queda ningún SDK ni lista fija que decida funciones en el frontend.
