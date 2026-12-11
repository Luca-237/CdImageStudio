# Calibración por regla de anillos y líneas rectas (CD-R 80 min)

Objetivo: calibrar un lote de CD-R sin marcar puntos en fotos, con la menor cantidad de discos.

## Qué es un lote

El grabador lee del disco el ATIP: el inicio del lead-in (sello de la fábrica o del tinte) y el
lead-out (la capacidad). **El ATIP solo no alcanza.** El repo tiene dos lotes Verbatim CMC con el mismo
ATIP `97m26s66f` y la misma capacidad cuyos radios difieren en 3 micras (presets `43437` y `97-26-66`).
Usar la calibración de uno en el otro tuerce el dibujo unos 400°: queda irreconocible.

La forma de la pista viene del molde (stamper) con el que se inyectó el disco, y el molde se identifica
con el código impreso en el anillo central transparente (por ejemplo `CD-R 80 CWLHT-1744 DL14`). Por
eso el lote es **ATIP + código del anillo**, que el usuario copia a mano. Al comparar se ignoran
espacios, guiones y mayúsculas.

| Situación del lote | Arranca en | Discos de prueba |
|---|---|---|
| Ya calibrado (mismo ATIP y mismo código de anillo) | listo | 0 |
| Código de anillo nuevo, pero hay otro lote calibrado con el mismo ATIP | ronda 3 | 2 |
| ATIP de una fábrica con preset medido (hoy: CMC `97m26s66f`) | ronda 3 | 2 |
| Desconocido | ronda 1 | 4 |

## Rondas 1 a 3: regla de anillos

Cada disco de prueba tiene dos zonas: A (26 a 37 mm del centro) y B (45 a 56 mm). Cada zona tiene
anillos finos agrupados de a 5 y separados por una banda oscura, como las marcas largas de una regla.
Cada anillo se dibuja con una hipótesis distinta del radio local de la pista y lleva rayos radiales.
Con la hipótesis correcta los rayos salen nítidos (sectores negros y blancos bien marcados); con una
incorrecta se tuercen en espiral y el anillo se ve gris parejo.

El usuario indica el anillo más nítido de cada zona (contando desde adentro, 1 = el más interior).
Con las dos respuestas se despejan el radio interior y el exterior.

| Ronda | Anillos por zona | Rango en zona A / B | Paso aprox. |
|---|---|---|---|
| 1 | 32 | ±0,62 / ±0,88 mm | 0,04 / 0,057 mm |
| 2 | 48 | ±0,12 / ±0,16 mm | 0,005 / 0,007 mm |
| 3 | 16 anillos × 8 sectores | ±0,012 / ±0,016 mm | 0,0002 / 0,00025 mm |

En la ronda 3 cada anillo se divide en 8 sectores; el sector k está marcado con k rayitas en la banda
interior de la zona, así que se cuenta igual mirando el disco de cualquier lado.

Los rangos de las rondas 2 y 3 dejan margen para elegir el anillo vecino al correcto en la ronda
anterior. Si el elegido queda en el borde del rango (los dos primeros o los dos últimos), el programa
lo rechaza: hay que repetir la ronda anterior (un disco más).

## Por qué hace falta la ronda 4

Un error de radio no desenfoca el dibujo: lo **tuerce**. Si el radio supuesto tiene un error δ, en cada
vuelta el dibujo se corre 2π·δ/r radianes, y en las ~21.000 vueltas de la zona de dibujo eso se acumula:
las líneas rectas salen curvas y el borde queda girado respecto del centro. Con 0,0001 mm ya son unos 10°.

La regla mide el radio local con un paso de unas 0,2 micras, y eso no alcanza. Simulado sobre 16 discos
al azar, después de la ronda 3:

| Lectura | Torsión del dibujo (de 26 a 57,5 mm) |
|---|---|
| Perfecta en las 3 rondas | mediana 7°, entre 2° y 19° |
| Un sector de más o de menos en la ronda 3 | mediana 24°, entre 13° y 54° |

## Ronda 4: líneas rectas (`CdLinePlan`)

El disco tiene dos bandas de 61 líneas radiales: A (26 a 40,5 mm) y B (42 a 57 mm), separadas por un
círculo oscuro fino. Cada línea se dibuja con una geometría un poco distinta, que agrega 1,5° de torsión
sobre su banda respecto de la vecina (rango ±45°). En el disco real solo la línea correcta sale **recta y
apuntando al centro del agujero**; las demás se inclinan para un lado o para el otro. Se verifica
apoyando una regla sobre la línea: el borde tiene que pasar por el medio del agujero. En la banda A,
cada línea de diferencia corre esa prolongación unos 1,9 mm en el centro; en la B, unos 4,2 mm.

- Numeración: la línea 1 tiene un bloque grueso en las dos puntas; la 2, solo en la punta de afuera, y
  eso marca el sentido de conteo. Cada quinta línea (5, 10, 15...) es el doble de gruesa. Entre la 61 y
  la 1 queda un hueco sin líneas.
- Independencia: la torsión de cada banda depende del radio interior y del exterior a la vez. Cada banda
  varía la geometría en la dirección que no cambia la torsión de la otra (las columnas de la inversa de
  la matriz 2×2 de derivadas), así que las dos respuestas se aplican juntas sin interferirse.
- Si la línea elegida está entre las dos primeras o las dos últimas, la torsión puede salirse del rango:
  el programa pide repetir la ronda 3.

Simulado (40 discos al azar por caso, modelo de dos parámetros):

| Antes de la ronda 4 | Lectura de la ronda 4 | Torsión final |
|---|---|---|
| Ronda 3 perfecta | perfecta | mediana 0,7°, máximo 1,4° |
| Ronda 3 perfecta | una línea de más o de menos | mediana 2,4°, máximo 4,1° |
| Ronda 3 con un error | perfecta | mediana 0,6°, máximo 1,4° (2 de 40 piden repetir la ronda 3) |

Sobre los presets medidos con paso de pista variable (CMC 43437, Ritek CD-RW), el modelo de dos
parámetros deja una torsión residual de 1,2° a 2,1° que ninguna ronda puede quitar: es el piso actual.

## Esperable

- **4 discos** para un lote desconocido (unos $3.200 a $800 cada uno), 5 si una lectura sale mal.
- **2 discos** para un molde nuevo de una fábrica ya calibrada o con preset.
- Torsión final de 1° a 4°, según cuán bien se lean las líneas.

Falta validar con discos reales: la simulación supone que el ojo distingue el anillo más nítido y la
línea más recta.

## Uso por línea de comandos

```
DiscImageStudio.exe cd-ruler-generate --output ronda1.wav --round 1
DiscImageStudio.exe cd-ruler-solve --record ronda1.ruler.json --a-ring 17 --b-ring 22
DiscImageStudio.exe cd-ruler-generate --output ronda2.wav --round 2 --r0 <r0> --r1 <r1>
DiscImageStudio.exe cd-ruler-solve --record ronda2.ruler.json --a-ring 30 --b-ring 25
DiscImageStudio.exe cd-ruler-generate --output ronda3.wav --round 3 --r0 <r0> --r1 <r1>
DiscImageStudio.exe cd-ruler-solve --record ronda3.ruler.json --a-ring 7 --a-sector 4 --b-ring 9 --b-sector 2
DiscImageStudio.exe cd-ruler-generate --output ronda4.wav --round 4 --r0 <r0> --r1 <r1>
DiscImageStudio.exe cd-ruler-solve --record ronda4.ruler.json --a-ring 31 --b-ring 29.5
```

En la ronda 4, `--a-ring` y `--b-ring` son las líneas rectas de cada banda. El WAV + CUE se graba como
CD de audio (ImgBurn o la grabación integrada). `--sectors` debe ser la cantidad de sectores que informa
el disco (ATIP); por defecto 359.849.

## Código

- `src/DiscImageStudio.Cd/CdRulerCalibration.cs`: plan de anillos (rondas 1 a 3).
- `src/DiscImageStudio.Cd/CdLineCalibration.cs`: plan de líneas rectas (ronda 4) y `CdCalibrationDiscs.Create`.
- `CdTrackGenerator.GenerateRuler` / `GenerateRulerToStream`: escritura de cualquier ronda a WAV o al grabador.
- `CdDiscModule`: comandos `cd-ruler-generate` y `cd-ruler-solve`.
- `src/DiscImageStudio.App/Wizard/CdCalibrationLibrary.cs`: lotes (ATIP + código de anillo) y puntos de partida.
- Pruebas: `CdRulerCalibrationTests.cs` (`--test-ruler`), `CdLineCalibrationTests.cs` (`--test-lines`),
  `WizardFlowTests.cs` (`--test-wizard`, asistente completo con grabadora simulada).
