# GEX Levels (gexterm) para ATAS

Indicador de ATAS que proyecta en el gráfico los mismos niveles que dibuja
`https://gexterm.duckdns.org`:

- **Call Wall · VOL** (verde, lado izquierdo)
- **Put Wall · VOL** (rojo, lado izquierdo)
- **Zero Gamma · VOL** (naranja punteado, lado derecho)
- **Call Wall · OI** y **Put Wall · OI** (lado derecho, como la web)
- **Niveles GEX principales**: los strikes con más GEX del momento, en verde si el
  GEX es positivo y en rojo si es negativo. Son las barras verdes y rojas de la web.
- **Perfil GEX**: histograma horizontal divergente por strike, como un Options
  Profile. Las barras verdes crecen desde el eje hacia la derecha (GEX positivo)
  y las rojas hacia la izquierda (GEX negativo). El eje es una línea fina a una
  distancia configurable a la derecha de la última vela. El ancho de cada barra es
  proporcional al mayor GEX absoluto del snapshot.

Los niveles salen de la misma API pública que usa la web (`/api/chart?symbol=NDX`)
y se calculan con la misma fórmula de `market-math.js`: gamma reportada por la cadena,
signo call/put, contratos (volumen u open interest), cruce por cero con interpolación
PCHIP y muros como el strike con mayor gamma de cada lado.

En un gráfico de **NQ** o **MNQ**, cada nivel se convierte a precio de NQ con el mismo
desfase que aplica la web: `nivel_NQ = nivel_NDX + (precio_NQ âˆ’ spot_NDX)`. El desfase
se toma del snapshot más reciente, así que los niveles siguen al precio del futuro
cuando la web actualiza.

## Instalación

1. Copia `GexLevels/bin/Release/net10.0-windows/GexLevels.dll` a
   `%APPDATA%\ATAS X\Indicators` (ATAS X) o `%APPDATA%\ATAS\Indicators` (ATAS clásico).
2. Si descargaste el archivo, desbloquÃ©alo: clic derecho â†’ Propiedades â†’ Desbloquear.
3. Abre o reinicia ATAS. Añade **GEX Levels (gexterm)** desde la lista de indicadores
   en un gráfico de NQ, MNQ o NDX (1 a 30 minutos; el indicador no depende de la
   temporalidad).

## Parámetros

| Parámetro | Defecto | Uso |
|---|---|---|
| Símbolo en la web | `NDX` | Ticker consultado en gexterm. No pongas `NQ`: la web no lo sirve por API. |
| Proyectar NDXâ†’NQ | SÃ­ | En grÃ¡ficos NQ/MNQ aplica el desfase NQ âˆ’ NDX. |
| Base del GEX | Volumen | Volumen u Open Interest. |
| Vencimiento | latest | latest (primer vencimiento listado), next, 0DTE o 90d. |
| Actualizar cada (seg) | 15 | Consulta a la web. La web recibe datos nuevos cada minuto. |
| Muros Call / Put | Sí | Líneas y etiquetas de los muros del peso elegido. |
| Muros OI | Sí | Añade los muros calculados con interés abierto (Call Wall y Put Wall OI, lado derecho). |
| Zero Gamma | Sí | Línea punteada naranja. |
| Niveles GEX principales | Sí | Strikes con más GEX: verde si positivo, rojo si negativo. |
| Cuántos niveles GEX | 3 | Cantidad máxima de esos niveles. |
| Fuerza mínima (%) | 25 | Un nivel entra solo si su GEX llega a ese porcentaje del mayor. Un nivel ya visible se queda hasta bajar un 20% bajo ese corte, así no salta cada minuto. |
| Colores | Web | Color de Call Wall VOL, Put Wall VOL, Call Wall OI, Put Wall OI, Zero Gamma, GEX positivo y GEX negativo. |
| Perfil GEX (histograma) | Sí | Histograma divergente por strike. El eje sigue a la última vela. |
| Distancia al gráfico (velas) | 3 | Separación del eje vertical respecto a la última vela, en velas. |
| Ancho máximo (px) | 320 | Ancho de la barra más grande. Las demás se escalan respecto a ella. |
| Grosor de barra (px) | 2 | Grosor de cada línea horizontal del perfil. |
| Opacidad (%) | 65 | Transparencia de las barras sobre el fondo. |
| Perfil positivo / negativo / eje | Verde / rojo / gris | Colores del histograma y de la línea central. |
| Mostrar estado | Sí | Panel abajo a la izquierda con la hora del dato y avisos de conexión o dato viejo. |
| Tamaño de etiquetas | 8 | Tamaño de fuente de las etiquetas y del panel. |

## Actualización y fallos

- El indicador consulta la web en segundo plano y pide solo los snapshots nuevos
  (`after=<último asOf>`). Un temporizador de 1 segundo repinta el gráfico cuando
  llega un dato nuevo, aunque el mercado esté quieto.
- Mientras no llega el primer snapshot, el panel muestra `conectando`.
- Si falla una consulta, se mantienen los últimos niveles y el panel muestra
  `sin conexión · último dato HH:MM:SS ET` en color naranja.
- Si la consulta funciona pero el snapshot tiene más de 3 minutos (la web dejó de
  publicar), el panel muestra `dato viejo · HH:MM:SS ET · hace N min · la web no
  actualiza` en naranja. Así un dato congelado no parece actual. Este aviso manda
  sobre el de conexión y también sale si la web no envía la hora del dato.
- La decisión del panel está en `GexStatus.cs` (sin tipos de ATAS) y las pruebas
  fuerzan la condición con un dato viejo simulado.
- Si el gráfico no es NQ/MNQ/NDX, el panel pide abrir uno compatible y no dibuja
  niveles en una escala equivocada.
- Las etiquetas que se cruzan se separan como en la web, con una línea guía hasta
  el nivel real. Un strike que ya sale como muro no se repite como nivel GEX.
- La elección de los niveles GEX está en `GexLevelPicker.cs` (sin tipos de ATAS):
  umbral inicial del 25% sobre el mayor GEX, hasta 3 niveles y separación mínima
  del 0,15% del precio; conserva histéresis del 20% entre datos parecidos.
- Las barras del perfil usan maxAbsValue para escalar hasta el ancho configurado,
  igual en ambos lados. El eje se recoloca para mantener ese ancho completo, así
  el zoom no encoge las barras. Cada strike se dibuja (mínimo 1 px) y el render lo
  convierte a píxeles con `GetYByPrice`.
- El perfil se dibuja antes que las líneas de niveles, así Call Wall, Put Wall y
  Zero Gamma quedan siempre encima. Las barras se recortan al rango visible de
  precios y no pasan del área del gráfico. Si la última vela no está en pantalla,
  el perfil no se dibuja.

## Compilar y probar

```bash
export PATH="$HOME/.dotnet:$PATH"
dotnet build GexLevels/GexLevels.csproj -c Release
dotnet run --project GexLevels.Tests/GexLevels.Tests.csproj -c Release
dotnet run --project GexLevels.Tests/GexLevels.Tests.csproj -c Release -- --live
```

Los tests comparan el cálculo con los valores que produce `market-math.js` de la web
sobre el mismo snapshot. `--live` consulta la API real y comprueba la descarga y el
snapshot incremental.

## Límites

- La API es privada del dueño de la web, sin contrato de estabilidad. Si cambia,
  el indicador lo muestra como error de conexión.
- Los datos de la web se actualizan aproximadamente cada minuto; no son por tick.
- El cálculo replica la vista `classic`; no incluye las vistas `state` ni `orderflow`.
