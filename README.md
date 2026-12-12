<div align="center">

# CD Studio

**Versión simplificada y en español de [Disc Image Studio](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio), pensada solo para CD-R de 80 min / 700 MB.**

Graba un dibujo visible en la cara de datos del CD, solo o junto con tu música, siguiendo un asistente paso a paso.

[![Descargar para Windows](https://img.shields.io/badge/Descargar-Windows%2010%20%2F%2011%20(.exe)-0078d6?style=flat-square)](https://github.com/Luca-237/CdImageStudio/releases/latest/download/DiscImageStudio-win-x64.exe)
![Idioma: español](https://img.shields.io/badge/Idioma-Espa%C3%B1ol-c60b1e?style=flat-square)
![Disco: CD-R 80 min / 700 MB](https://img.shields.io/badge/Disco-CD--R%2080%20min%20%2F%20700%20MB-555555?style=flat-square)
![Windows 10 / 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078d6?style=flat-square)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512bd4?style=flat-square)
[![Licencia: GPL-3.0-or-later](https://img.shields.io/badge/Licencia-GPL--3.0--or--later-blue?style=flat-square)](LICENSE)

<img src="docs/images/case1.jpg" alt="Ejemplo de dibujo grabado en un disco (foto del proyecto original)" height="260">

<sub>Foto de ejemplo del proyecto original Disc Image Studio.</sub>

</div>

---

> **Esta no es la versión oficial.** CD Studio es una modificación de Disc Image Studio, creado por
> **JiaFeiMiao-K-Cat y colaboradores**. Todo el motor que convierte una imagen en un dibujo sobre el disco
> es obra suya. Si buscás DVD, Blu-ray, dibujos en color, otros idiomas o todas las opciones avanzadas,
> usá el [proyecto original](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio).

## Qué cambia respecto del original

| | Disc Image Studio (original) | CD Studio (esta versión) |
|---|---|---|
| Discos | CD, DVD y Blu-ray de una capa | Solo CD-R de 80 min / 700 MB |
| Idioma | Varios idiomas | Español |
| Interfaz | Editor completo con pestañas | Asistente de 5 pasos con vista previa siempre visible |
| Calibración | Manual, con fotos del disco y parámetros | Reconoce el lote del disco y lo calibra con 2 o 3 discos de prueba y una foto del celular de cada uno |
| Grabación | Integrada o exportando imágenes | Integrada con un botón, o exportando con una guía paso a paso |

El editor completo del original sigue incluido: desde el asistente se abre con **Modo avanzado**.

## Los dos modos

- **Solo imagen:** todo el disco es dibujo. Se graba como un CD de audio de una pista que suena a ruido;
  el disco es un objeto de colección.
- **Datos + imagen:** tus archivos (MP3, WAV, FLAC, fotos...) ocupan un anillo del disco, adentro o en el
  borde de afuera, y el dibujo va en el resto. Se escucha en la PC, en autos y en equipos que leen MP3; un
  reproductor de CD de audio clásico no lo lee.

## Paso a paso

1. **Disco:** tocás «Detectar disco». El programa lee el código de fábrica que trae grabado el CD-R (ATIP)
   y vos copiás el código impreso en el anillo central transparente. Con los dos reconoce el lote; si ya
   está calibrado, pasás directo al paso siguiente.
2. **Modo:** solo imagen, o datos + imagen.
3. **Archivos** (solo en datos + imagen): elegís la carpeta con la música. Una barra muestra cuánto ocupa
   y cuánto disco queda para el dibujo.
4. **Diseño:** elegís la imagen y ajustás tamaño, giro y brillo. La vista previa muestra cómo queda la cara
   grabada y, en azul, la zona de los archivos.
5. **Grabar:** revisás el resumen y grabás a la velocidad más baja que acepte la grabadora.

## Calibración por lote

Cada fábrica y cada molde de CD-R ubican las pistas un poco distinto, y una diferencia de una diez milésima
de milímetro alcanza para que el dibujo salga torcido. Por eso CD Studio calibra **por lote**, no por marca:

- El lote es el código de fábrica (ATIP, lo lee el programa) más el código del anillo central (lo copiás
  vos). El ATIP solo no alcanza: hay lotes con el mismo ATIP que difieren lo suficiente para arruinar el dibujo.
- Un lote nuevo se calibra con **2 o 3 discos de prueba**. Grabás el disco, le sacás una foto con el celular,
  la cargás y tocás el borde del disco sobre la foto: el programa mide solo cuánto se torció el dibujo. No hay
  que contar anillos ni elegir líneas. Al lado de cada paso se ve un ejemplo de cómo tiene que quedar el disco.
- Un molde nuevo de una fábrica que ya calibraste, o de una fábrica que el proyecto original midió, se
  calibra con 1 o 2 discos.
- La calibración queda guardada en la PC: los próximos discos del mismo lote no gastan discos de prueba.
- Si una foto salió mal, «Deshacer la última foto» vuelve al mismo disco para cargar otra: no se graba nada.
- Las calibraciones hechas con los discos de anillos de la versión 1.8 no se usan: ese lote se calibra de nuevo.

Los detalles, y cómo sacar la foto, están en [docs/CALIBRACION_FOTO.md](docs/CALIBRACION_FOTO.md).

## Plan B: grabar con otro programa

Si la grabación integrada falla, o querés grabar en otra PC, el paso 5 exporta el disco a un archivo:

- **Solo imagen:** `.wav` + `.cue` (se abre el `.cue`).
- **Datos + imagen:** `.iso`.

Junto al archivo queda `COMO-GRABAR.txt` con los pasos para grabarlo con ImgBurn según el modo. Los discos
de calibración también se pueden exportar así.

## Descarga

Descargá el ejecutable portable para **Windows 10 / 11 (64 bits)**:

- **[Descargar CD Studio para Windows (`DiscImageStudio-win-x64.exe`)](https://github.com/Luca-237/CdImageStudio/releases/latest/download/DiscImageStudio-win-x64.exe)**
- [Ver todas las versiones y sumas SHA-256 (Releases)](https://github.com/Luca-237/CdImageStudio/releases)

### Demo para probar sin grabadora ni disco

- **[Descargar la demo (`DiscImageStudio-demo-win-x64.exe`)](https://github.com/Luca-237/CdImageStudio/releases/latest/download/DiscImageStudio-demo-win-x64.exe)**

Es el mismo programa con una grabadora y un CD-R simulados: recorre los 5 pasos como si hubiera un disco en la
bandeja, sin grabar nada. Para calibrar, «Usar foto de ejemplo (demo)» carga una foto simulada del disco de
prueba, donde marcás el borde y medís igual que con una foto real. Las calibraciones de la demo se guardan
aparte y se borran cada vez que se abre. También se abre la demo con `DiscImageStudio.exe --demo`.

## Requisitos

- Windows 10 u 11 de 64 bits (Intel o AMD).
- Una grabadora de CD.
- CD-R de 80 min / 700 MB vírgenes, del mismo lote (mismo código de anillo). CD-RW no se recomienda.

El ejecutable trae todo incluido: no hace falta instalar .NET ni nada más. Como no está firmado, Windows
puede mostrar «Windows protegió su PC»: tocá **Más información** y después **Ejecutar de todas formas**.

## Compilar desde el código

Con el [SDK de .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0) instalado:

```powershell
dotnet publish src\DiscImageStudio.App\DiscImageStudio.App.csproj -c Release -r win-x64 --self-contained true -o artifacts\cdstudio -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

El programa queda en `artifacts\cdstudio\DiscImageStudio.exe`.

## Estado

Versión en desarrollo. La calibración por lote y el asistente están probados con simulaciones; la
validación con discos y grabadoras reales está en curso.

## Créditos

- **[Disc Image Studio](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio)**, de **JiaFeiMiao-K-Cat** y
  colaboradores (entre ellos Catho168): motor de generación del dibujo, modelo físico del disco, grabación
  con Windows (IMAPI2), presets de discos medidos y el editor completo del modo avanzado.
- **[CDImage](https://github.com/arduinocelentano/cdimage)**, de **arduinocelentano**: el intercalado de CD
  del original incluye código portado de este proyecto.
- Las fuentes tipográficas y otros componentes de terceros conservan sus propias licencias; ver
  [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

El README original, en chino y otros idiomas, está en [docs/README.zh-CN.md](docs/README.zh-CN.md) y
[docs/README.es.md](docs/README.es.md) (español).

## Licencia

Igual que el original, CD Studio se distribuye bajo la
[GNU General Public License v3.0 o posterior](LICENSE) (`GPL-3.0-or-later`); ver también el
[aviso de licencia](LICENSE-NOTICE.md). Podés usarlo, modificarlo y redistribuirlo respetando esa licencia:
si lo distribuís, tenés que ofrecer también el código fuente. Se entrega sin garantía de ningún tipo.
