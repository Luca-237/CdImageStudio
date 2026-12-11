# Calibración por regla de anillos (CD-R TDK 80 min)

Objetivo: calibrar un lote de CD-R sin marcar puntos en fotos, con la menor cantidad de discos.

## Idea

Cada disco de prueba tiene dos zonas: A (26 a 37 mm del centro) y B (45 a 56 mm). Cada zona tiene
anillos finos agrupados de a 5 y separados por una banda oscura, como las marcas largas de una regla.
Cada anillo se dibuja con una hipótesis distinta del radio local de la pista y lleva rayos radiales.
Con la hipótesis correcta los rayos salen nítidos (sectores negros y blancos bien marcados); con una
incorrecta se tuercen en espiral y el anillo se ve gris parejo.

El usuario indica el anillo más nítido de cada zona (contando desde adentro, 1 = el más interior).
Con las dos respuestas se despejan el radio interior y el exterior.

## Por qué hace falta tanta precisión

Si el radio supuesto tiene un error δ, después de N vueltas el dibujo se corre 2π·N·δ / r radianes.
Un disco de 80 min tiene unas 21.000 vueltas en la zona de dibujo, así que un error de solo 0,0001 mm
ya gira el dibujo unos 10° entre el centro y el borde. Los presets medidos del repo usan 6 decimales
por eso. Un solo disco no alcanza para pasar de "no sé nada" (±0,6 mm) a esa precisión.

## Rondas (valores en `CdRulerRoundSpec.ForRound`)

| Ronda | Anillos por zona | Rango en zona A / B | Paso aprox. |
|---|---|---|---|
| 1 | 32 | ±0,62 / ±0,88 mm | 0,04 / 0,057 mm |
| 2 | 48 | ±0,12 / ±0,16 mm | 0,005 / 0,007 mm |
| 3 | 16 anillos × 8 sectores | ±0,012 / ±0,016 mm | 0,0002 / 0,00025 mm |

En la ronda 3 cada anillo se divide en 8 sectores; el sector k está marcado con k rayitas en la banda
interior de la zona, así que se cuenta igual mirando el disco de cualquier lado.

Los rangos de las rondas 2 y 3 dejan margen para elegir el anillo vecino al correcto en la ronda
anterior. Si el elegido queda en el borde del rango (los dos primeros o los dos últimos), el comando
de resolución lo rechaza: hay que repetir la ronda anterior (un disco más).

## Simulación

Simulado sobre discos "verdaderos" al azar dentro del rango de los presets conocidos
(radio interior 24,45 a 25,35 mm, exterior 57,05 a 58,55 mm):

- Eligiendo siempre el anillo más nítido: error final menor a 0,00016 mm en 10 de 10 casos.
- Equivocándose por un anillo en cada ronda: 8 de 10 casos terminan por debajo de 0,0013 mm; en los
  otros 2 la ronda 3 queda fuera de rango y se ve sin ningún sector nítido, por lo que hay que repetir.

Esperable: **3 discos desde cero**, 4 si una lectura sale mal. Si el fabricante (ATIP) coincide con un
preset medido, se arranca en la ronda 2 o 3.

Falta validar con discos reales: la simulación supone que el ojo distingue el anillo con más contraste.

## Uso por línea de comandos

```
DiscImageStudio.exe cd-ruler-generate --output ronda1.wav --round 1
DiscImageStudio.exe cd-ruler-solve --record ronda1.ruler.json --a-ring 17 --b-ring 22
DiscImageStudio.exe cd-ruler-generate --output ronda2.wav --round 2 --r0 <r0> --r1 <r1>
DiscImageStudio.exe cd-ruler-solve --record ronda2.ruler.json --a-ring 30 --b-ring 25
DiscImageStudio.exe cd-ruler-generate --output ronda3.wav --round 3 --r0 <r0> --r1 <r1>
DiscImageStudio.exe cd-ruler-solve --record ronda3.ruler.json --a-ring 7 --a-sector 4 --b-ring 9 --b-sector 2
```

El WAV + CUE se graba como CD de audio (ImgBurn o la grabación integrada). `--sectors` debe ser la
cantidad de sectores que informa el disco (ATIP); por defecto 359.849.

## Código

- `src/DiscImageStudio.Cd/CdRulerCalibration.cs`: plan de anillos, muestreo por byte y cálculo inverso.
- `CdTrackGenerator.GenerateRuler` / `GenerateRulerToStream`: escritura a WAV o al grabador.
- `CdDiscModule`: comandos `cd-ruler-generate` y `cd-ruler-solve`.
- `tests/DiscImageStudio.ArchitectureTests/CdRulerCalibrationTests.cs` (`--test-ruler`): simula las
  tres rondas sobre un disco conocido.
