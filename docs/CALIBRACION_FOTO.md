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
cargar otra foto. Si la foto tiene mucho reflejo o poco contraste, el asistente mismo pide otra foto del mismo
disco y las combina.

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
- **Reflejos:** la foto se carga en color y el brillo es el promedio de los tres colores (el dye quemado los
  oscurece parejo). El arcoíris es muy colorido y una lámpara satura a blanco. Se dejan afuera las zonas mucho
  más coloridas que lo normal del disco (el límite sale de la misma foto, porque cada dye tiene su color) y las
  zonas con muchos píxeles saturados, con un margen de 3 píxeles. Se decide por zonas de unos 2 mm y no píxel
  por píxel: en el borde de un reflejo, las partes claras del dibujo llegan al límite antes que las oscuras, y
  sacar solo unas dibujaba una media luna falsa (en simulación, fotos con arcoíris salían hasta 80° giradas).
  En cada radio con un hueco, el brillo se ajusta por mínimos cuadrados con hasta el sexto armónico: el dibujo
  tiene bordes nítidos, y con solo dos armónicos los demás se filtraban por el hueco.
- **Ubicación del disco:** una elipse por los puntos del borde da la escala y la inclinación. La perspectiva de
  una cámara inclinada, vista a través de esa elipse, es una transformación proyectiva que deja el borde como
  círculo; esas transformaciones quedan fijadas por dónde cae el centro del disco. Ese punto se busca haciendo
  más nítidos a la vez el agujero y los círculos guía, y con él cada círculo del disco se lee con su propio
  centro, tamaño y forma exactos. Cada borde pesa según cuánto sobresale su nitidez del grano de la foto (el
  grano se mide comparando los ángulos pares con los impares, que comparten el borde pero no el ruido): en una
  foto tenue los círculos guía casi no se ven, y contados igual que el agujero dejaban que el ruido moviera el
  centro casi 1 mm.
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
- **Varias fotos juntas:** todos los discos de ajuste de un lote miden la misma pista, sea cual sea la
  suposición con la que se dibujaron. Las fotos medidas con precisión se promedian, cada una según su
  incertidumbre (1 / incertidumbre²); una foto que no coincide con las demás más de lo que su incertidumbre
  permite queda afuera, empezando por la menos segura. Así una foto con mucho reflejo no decide sola.
- **Fin:** un disco de ajuste medido con precisión que estaba girado menos de 45° entre el centro y el borde
  termina la calibración con la corrección aplicada (la combinación de todas sus fotos precisas). Si las fotos
  juntas todavía no son seguras (incertidumbre mayor a 150°: en simulación, fotos así suelen errar entre 15° y
  25°), el asistente pide otra foto del mismo disco, sin grabar otro, hasta 3 fotos por disco.

Código: `src/DiscImageStudio.Cd/CdSpiralCalibration.cs` (discos), `CdPhotoAnalyzer.cs` (medición),
`CdSpiralPreview.cs` (ejemplos del asistente). Pruebas con fotos simuladas (inclinación, reflejos, poco
contraste, foto en espejo, puntos del borde imprecisos, arcoíris y lámpara en color, borde automático):
`DiscImageStudio.ArchitectureTests --test-photo`. Por defecto las pruebas usan el borde automático;
`CDSTUDIO_PHOTO_MARKED_RIM=1` usa los puntos marcados. Código del borde: `CdPhotoRimDetector.cs`; combinación
de fotos: `CdPhotoCombination.cs`.

La prueba «batches» simula lotes enteros como los recorre el asistente: un lote con radios de pista al azar en
todo el rango de 80 minutos (uno de cada cuatro arranca desde un molde hermano), el disco de búsqueda, los
discos de ajuste hasta que el dibujo sale derecho, y cada foto sacada de otra manera al azar (tamaño, cuánto
ocupa el disco, inclinación, contraste, ruido, desenfoque, reflejo, espejo, grabado claro, arcoíris). Pasa si el
disco final queda girado 10° o menos, con menos de 20 µm de error en el radio y en 4 discos o menos.
`CDSTUDIO_PHOTO_BATCHES` (8 por defecto) y `CDSTUDIO_PHOTO_FIRST_BATCH` eligen cuáles.
