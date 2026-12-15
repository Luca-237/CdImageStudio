# Calibración con foto del disco

Desde la versión 1.9, CD Studio calibra cada lote de CD-R con una **foto del celular** de cada disco de prueba.
Ya no hay que contar anillos ni elegir líneas: tocás el borde del disco sobre la foto y el programa mide solo.

## Por qué cambió

Con los discos de anillos (versiones 1.8.x) había que leer a ojo cuál anillo o cuál línea se veía mejor. En un
CD-R el dibujo se ve tenue y con reflejos de colores, así que es fácil leer mal, y un número mal leído arrastra
el error a todos los discos siguientes: el dibujo final sale torcido o irreconocible aunque se hayan gastado
varios discos. Las calibraciones hechas con los discos de anillos no se usan: el lote se calibra otra vez.

## Cuántos discos

- **Lote nuevo de una fábrica desconocida:** 2 o 3 discos. Un disco de búsqueda y uno o dos de ajuste.
- **Otro molde de una fábrica ya calibrada** (mismo código ATIP), o una fábrica con medición del proyecto
  original: 1 o 2 discos de ajuste.
- **Lote ya calibrado:** ninguno.

Si una foto sale mal, no hace falta grabar otro disco: «Deshacer la última foto» vuelve al mismo disco para
cargar otra foto.

## Los discos de prueba

Todos dibujan una **media luna oscura** con una muesca chica, más circulitos finos cada 2 mm que le sirven al
programa de referencia. La media luna se dibuja girando con el radio: si la geometría que supone el programa
es la del disco, el borde de la media luna sale derecho del centro al borde; si no, se enrosca. Cuánto se
enrosca, y para qué lado, es justamente lo que se mide en la foto.

- **Disco de búsqueda (1):** dos zonas, adentro y afuera, separadas por un anillo oscuro. En cada zona la media
  luna se dibuja con una geometría que va cambiando de a poco, así que casi todo se ve como remolinos finos y,
  en algún lugar de cada zona, el remolino se afloja. Dónde se afloja dice la geometría del disco.
- **Disco de ajuste (2 y siguientes):** toda la cara grabada con la mejor geometría conocida, en anillos de
  1 mm que alternan la media luna clara y oscura (así se cancelan los reflejos de la foto). Si sale casi
  derecho, la calibración termina; si no, el programa mide cuánto está girado y dibuja otro con la corrección.

El asistente muestra al lado de cada paso cómo se ve el disco que vas a fotografiar.

## Cómo sacar la foto

- El disco apoyado sobre algo oscuro y liso, la cara grabada hacia arriba.
- El celular **de frente**, paralelo al disco, y el disco ocupando casi toda la foto.
- Luz pareja y de costado. Sin flash, y sin que se refleje una lámpara o una ventana sobre el disco.
- Pasá la foto a la PC sin recortarla ni editarla. Las fotos en espejo (cámara frontal) se detectan solas.

En el programa: «Cargar foto del disco». El programa busca solo el borde de afuera del disco y lo dibuja en
verde; si la línea sigue el borde, «Medir la foto». Si no lo sigue (sombra, dedo, fondo claro), «Marcar a mano»
y tocá el borde en 6 a 10 lugares repartidos alrededor. Lo que se ve en rojo sobre la foto son reflejos
(arcoíris o una lámpara): no se usan para medir. Si casi todo el disco sale rojo, sacá otra foto con otra luz.

## Cómo mide (resumen técnico)

- **Borde automático:** en una copia chica de la foto se separa el disco del fondo (umbral de Otsu, la región
  más grande); desde su centro, en 360 direcciones, el borde es donde el brillo cae más, leído a fracción de
  píxel. Una elipse por esos puntos, descartando los que no coinciden (RANSAC), y una segunda búsqueda cerca de
  esa elipse. Si el borde no se ve en al menos la mitad de la vuelta, se marca a mano.
- **Reflejos:** la foto se carga en color. El dye quemado oscurece parejo los tres colores; el arcoíris es muy
  colorido y una lámpara satura a blanco. Se dejan afuera los píxeles mucho más coloridos que lo normal del
  disco (el límite sale de la misma foto, porque cada dye tiene su color) y los saturados, con un margen de
  3 píxeles. En cada radio, los armónicos se ajustan por mínimos cuadrados a la parte del círculo que queda.
- **Ubicación del disco:** una elipse por los puntos del borde da la escala y la inclinación. La perspectiva de
  una cámara inclinada, vista a través de esa elipse, es una transformación proyectiva que deja el borde como
  círculo; esas transformaciones quedan fijadas por dónde cae el centro del disco. Ese punto se busca haciendo
  más nítidos a la vez el agujero y los círculos guía, y con él cada círculo del disco se lee con su propio
  centro, tamaño y forma exactos.
- **Disco de búsqueda:** de la foto se saca el primer armónico angular del brillo en cada radio. Su fase avanza
  con el radio tanto más rápido cuanto más lejos está la geometría supuesta de la real; la velocidad medida en
  cada radio se ajusta con el modelo de la pista (radio interior, radio exterior y escala de la foto), primero
  con una búsqueda en grilla en todo el rango de los CD-R de 80 min y después por mínimos cuadrados.
- **Disco de ajuste:** los círculos guía, que caen donde la geometría supuesta dice con pocos micrómetros de
  error, dan la escala exacta de la foto. Se invierte el signo de los anillos alternados, se suaviza, y la fase
  de centro a borde se ajusta con el modelo de la pista. Donde el dibujo se ve tenue la fase puede saltar una
  vuelta entera; por eso el ajuste la compara con el modelo solo módulo una vuelta: primero una grilla de
  radios (cada 1 µm, ±60 µm alrededor de lo supuesto) que maximiza la coherencia |Σ w·e^{i(fase − modelo)}|, y
  después mínimos cuadrados desde ahí. La medida es precisa si esa coherencia es al menos 0,65. Si el disco estaba demasiado girado para
  eso, se usa la velocidad de giro como en el disco de búsqueda.
- **Fin:** un disco de ajuste medido con precisión que estaba girado menos de 45° entre el centro y el borde
  termina la calibración con la corrección aplicada.

Código: `src/DiscImageStudio.Cd/CdSpiralCalibration.cs` (discos), `CdPhotoAnalyzer.cs` (medición),
`CdSpiralPreview.cs` (ejemplos del asistente). Pruebas con fotos simuladas (inclinación, reflejos, poco
contraste, foto en espejo, puntos del borde imprecisos, arcoíris y lámpara en color, borde automático):
`DiscImageStudio.ArchitectureTests --test-photo`. Por defecto las pruebas usan el borde automático;
`CDSTUDIO_PHOTO_MARKED_RIM=1` usa los puntos marcados. Código del borde: `CdPhotoRimDetector.cs`.
