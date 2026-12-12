using System.IO;
using System.Text;

namespace DiscImageStudio.Wizard;

/// <summary>What is being handed to an external burner.</summary>
internal enum WizardExportKind
{
    /// <summary>Picture only: one CD-DA track, WAV + CUE.</summary>
    ImageOnly,

    /// <summary>Files + picture: one Mode 1 data track, ISO.</summary>
    DataAndImage,

    /// <summary>Ruler calibration disc: WAV + CUE, same rules as picture only.</summary>
    Calibration,
}

/// <summary>Step-by-step instructions for burning an exported file with another program.</summary>
internal static class WizardBurnGuide
{
    internal const string FileName = "COMO-GRABAR.txt";

    internal static string Title(WizardExportKind kind) => kind switch
    {
        WizardExportKind.DataAndImage => "Cómo grabar: datos + imagen (archivo .iso)",
        WizardExportKind.Calibration => "Cómo grabar: disco de calibración (archivos .wav + .cue)",
        _ => "Cómo grabar: solo imagen (archivos .wav + .cue)",
    };

    internal static string Text(WizardExportKind kind, string? exportedFile = null)
    {
        bool audio = kind != WizardExportKind.DataAndImage;
        string open = audio ? ".cue" : ".iso";
        string name = exportedFile is null ? $"el archivo {open}"
            : $"«{Path.GetFileName(audio ? Path.ChangeExtension(exportedFile, ".cue") : exportedFile)}»";
        StringBuilder text = new();
        text.AppendLine(Title(kind));
        text.AppendLine(new string('=', Title(kind).Length));
        text.AppendLine();
        text.AppendLine("Esta guía sirve si la grabación directa desde CD Studio falla o si querés grabar en otra PC.");
        text.AppendLine("La forma recomendada sigue siendo el botón «Grabar» del programa: elige sola la velocidad más baja");
        text.AppendLine("y controla que el disco sea del mismo lote calibrado.");
        text.AppendLine();
        text.AppendLine("ANTES DE EMPEZAR");
        text.AppendLine("- Usá un CD-R 80 min virgen DEL MISMO LOTE con el que calibraste: mismo código de fábrica y mismo");
        text.AppendLine("  código impreso en el anillo central. Con otro lote el dibujo sale torcido o irreconocible.");
        text.AppendLine("- No muevas, renombres ni separes los archivos exportados: van juntos en la misma carpeta.");
        if (audio)
            text.AppendLine("  El .cue apunta al .wav por su nombre; si renombrás uno, el otro no lo encuentra.");
        text.AppendLine("- Programa recomendado: ImgBurn (gratis, para Windows). Bajalo solo de su página oficial,");
        text.AppendLine("  imgburn.com, y en el instalador destildá cualquier programa extra que ofrezca.");
        text.AppendLine();
        text.AppendLine("PASOS EN IMGBURN");
        text.AppendLine("1. Abrí ImgBurn y elegí «Write image file to disc» (grabar imagen en disco).");
        text.AppendLine($"2. En «Source» (origen) tocá el ícono de carpeta y abrí {name}.");
        if (audio)
            text.AppendLine("   Importante: abrí el .cue, NO el .wav. Si abrís el .wav, ImgBurn no lo graba como corresponde.");
        else
            text.AppendLine("   Es un único archivo .iso; no hace falta nada más.");
        text.AppendLine("3. En «Destination» elegí la grabadora de CD.");
        text.AppendLine("4. En «Write Speed» elegí la velocidad MÁS BAJA de la lista (por ejemplo 4x o 8x).");
        text.AppendLine("   A menor velocidad, el dibujo queda más contrastado.");
        text.AppendLine("5. Dejá «Test Mode» destildado (si queda tildado, simula y no graba nada).");
        if (audio)
        {
            text.AppendLine("6. «Verify» podés dejarlo destildado: el disco suena a ruido y verificarlo no aporta.");
            text.AppendLine("7. Si ImgBurn avisa que el disco va a quedar muy lleno o pregunta por «overburn», tocá «No»");
            text.AppendLine("   y revisá que el CD sea de 80 min: el archivo ya está hecho a la medida exacta del lote.");
        }
        else
        {
            text.AppendLine("6. Tildá «Verify» si querés que compruebe los archivos al terminar (tarda unos minutos más).");
            text.AppendLine("7. Si ImgBurn muestra una opción de modo de escritura, dejala en «DAO/SAO» (disco de una vez),");
            text.AppendLine("   no en «TAO». En TAO el disco puede no alcanzar y el dibujo puede correrse.");
        }
        text.AppendLine("8. Tocá el botón grande de grabar (el disco con la flecha) y esperá. No uses la PC para cosas pesadas");
        text.AppendLine("   mientras graba. Tarda entre 10 y 25 minutos según la velocidad.");
        text.AppendLine();
        text.AppendLine("QUÉ NO USAR");
        if (audio)
        {
            text.AppendLine("- No lo grabes como «CD de audio» desde Windows Media Player, iTunes ni arrastrando el .wav:");
            text.AppendLine("  esos programas agregan pausas y cambian el comienzo de la pista, y el dibujo se rompe.");
        }
        else
        {
            text.AppendLine("- No copies los archivos de música a mano a un CD: el dibujo está dentro del .iso.");
            text.AppendLine("- Evitá «Grabar imagen de disco» de Windows: graba en modo pista (TAO) y el .iso usa casi todo");
            text.AppendLine("  el disco, así que puede no entrar.");
        }
        text.AppendLine("- No uses CD-RW ni discos de otra marca o lote sin calibrarlos antes.");
        text.AppendLine();
        text.AppendLine("CÓMO QUEDA");
        switch (kind)
        {
            case WizardExportKind.DataAndImage:
                text.AppendLine("- En la PC se abre como un disco con tus archivos (MP3, WAV, etc.).");
                text.AppendLine("- Suena en la PC, en equipos y autos que leen MP3; un reproductor de CD de audio clásico no lo lee.");
                text.AppendLine("- El dibujo se ve en la cara grabada, con luz y de costado.");
                break;
            case WizardExportKind.Calibration:
                text.AppendLine("- El disco suena a ruido: es solo para sacarle una foto.");
                text.AppendLine("- Sacale una foto con el celular (de frente, el disco ocupando casi toda la foto, luz pareja y sin");
                text.AppendLine("  reflejos de lámparas) y cargala en CD Studio, paso 1, «Calibración del lote» > «Cargar foto del disco».");
                break;
            default:
                text.AppendLine("- Es un CD de audio de una pista que suena a ruido: el disco es el dibujo.");
                text.AppendLine("- El dibujo se ve en la cara grabada, con luz y de costado.");
                break;
        }
        return text.ToString();
    }

    internal static string Save(string folder, WizardExportKind kind, string exportedFile)
    {
        string path = Path.Combine(folder, FileName);
        File.WriteAllText(path, Text(kind, exportedFile).Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }
}
