using System.Buffers.Binary;
using System.IO.Compression;

namespace SpokaPilote.Core.Infrastructure;

/// <summary>
/// Lecture d'un .cab à fichier unique (format Microsoft Cabinet, compression MSZIP ou aucune), sans outil externe : la
/// console centrale tourne dans un conteneur Linux, sans expand.exe, et doit lire l'index des catalogues Dell
/// (CatalogIndexPC.cab) pour précharger le catalogue de chaque modèle. Le poste, lui, extrait ses catalogues avec
/// expand.exe (<c>Archive</c>). Ce fichier est compilé tel quel dans SpokaPilote.Server (lien de fichier dans le
/// .csproj) : bibliothèque de base uniquement, rien de propre à Windows.
/// <para>
/// Aucune confiance n'est accordée au contenu : tailles bornées (<paramref name="maxBytes"/>), cabinets multiples,
/// dossiers multiples et compressions autres que MSZIP refusés (InvalidDataException).
/// </para>
/// </summary>
internal static class CabinetReader
{
    private const int MsZipBlock = 32 * 1024;

    /// <summary>Contenu du fichier unique du cabinet (au plus <paramref name="maxBytes"/> octets décompressés).</summary>
    public static byte[] ExtractSingleFile(byte[] cab, long maxBytes)
    {
        ReadOnlySpan<byte> data = cab;
        if (data.Length < 36 || !data[..4].SequenceEqual("MSCF"u8)) throw new InvalidDataException("pas un fichier .cab (signature MSCF absente)");
        var coffFiles = U32(data, 16);
        var folders = U16(data, 26);
        var files = U16(data, 28);
        var flags = U16(data, 30);
        if ((flags & 0x3) != 0) throw new InvalidDataException("cabinet réparti sur plusieurs fichiers : non pris en charge");
        if (folders != 1 || files != 1) throw new InvalidDataException($"{files} fichier(s) dans {folders} dossier(s) : un seul fichier attendu");

        var offset = 36;
        int folderReserve = 0, dataReserve = 0;
        if ((flags & 0x4) != 0)
        {
            Need(data, offset, 4);
            var headerReserve = U16(data, offset);
            folderReserve = data[offset + 2];
            dataReserve = data[offset + 3];
            offset += 4 + headerReserve;
        }

        // CFFOLDER : début des blocs, nombre de blocs, compression.
        Need(data, offset, 8);
        var firstBlock = U32(data, offset);
        var blocks = U16(data, offset + 4);
        var compression = U16(data, offset + 6) & 0x0F;
        if (compression is not (0 or 1)) throw new InvalidDataException($"compression {compression} non prise en charge (MSZIP ou aucune attendue)");

        // CFFILE : taille et position du fichier dans le dossier décompressé.
        Need(data, (int)coffFiles, 16);
        var fileSize = U32(data, (int)coffFiles);
        var fileOffset = U32(data, (int)coffFiles + 4);
        if (fileSize > maxBytes || fileOffset > maxBytes - fileSize)
            throw new InvalidDataException($"fichier de {fileSize} octets : au-delà de la limite de {maxBytes} octets");

        var expected = (long)fileOffset + fileSize;
        var output = new MemoryStream((int)Math.Min(expected, int.MaxValue));
        var position = (int)firstBlock;
        for (var i = 0; i < blocks && output.Length < expected; i++)
        {
            // CFDATA : somme de contrôle (4), octets compressés (2), octets décompressés (2), réserve, données.
            Need(data, position, 8 + dataReserve);
            var compressed = U16(data, position + 4);
            var uncompressed = U16(data, position + 6);
            var start = position + 8 + dataReserve;
            Need(data, start, compressed);
            if (uncompressed > MsZipBlock) throw new InvalidDataException("bloc de plus de 32 Ko");
            var block = data.Slice(start, compressed);
            if (compression == 0)
            {
                if (compressed != uncompressed) throw new InvalidDataException("bloc non compressé de taille incohérente");
                output.Write(block);
            }
            else
            {
                Inflate(block, output, uncompressed);
            }
            if (output.Length > maxBytes) throw new InvalidDataException($"contenu au-delà de la limite de {maxBytes} octets");
            position = start + compressed;
        }
        if (output.Length < expected) throw new InvalidDataException("cabinet tronqué");
        return output.GetBuffer().AsSpan((int)fileOffset, (int)fileSize).ToArray();
    }

    /// <summary>
    /// Bloc MSZIP : « CK » puis un flux deflate qui peut faire référence aux 32 derniers Ko décompressés des blocs
    /// précédents. Ce dictionnaire est fourni à DeflateStream sous forme d'un bloc « stocké » placé devant le bloc
    /// (un bloc stocké se termine sur une frontière d'octet, où commence justement le flux du bloc MSZIP) ; les octets
    /// de ce préfixe sont ensuite écartés.
    /// </summary>
    private static void Inflate(ReadOnlySpan<byte> block, MemoryStream output, int uncompressed)
    {
        if (block.Length < 2 || block[0] != (byte)'C' || block[1] != (byte)'K') throw new InvalidDataException("bloc MSZIP sans en-tête CK");
        var historyLength = (int)Math.Min(output.Length, MsZipBlock);
        var input = new byte[5 + historyLength + block.Length - 2];
        if (historyLength > 0)
        {
            input[0] = 0x00; // BFINAL = 0, BTYPE = 00 (stocké)
            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(1), (ushort)historyLength);
            BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(3), (ushort)~historyLength);
            output.GetBuffer().AsSpan((int)(output.Length - historyLength), historyLength).CopyTo(input.AsSpan(5));
        }
        var prefix = historyLength > 0 ? 5 + historyLength : 0;
        block[2..].CopyTo(input.AsSpan(prefix));
        using var inflater = new DeflateStream(new MemoryStream(input, 0, prefix + block.Length - 2), CompressionMode.Decompress);
        var buffer = new byte[historyLength + uncompressed + 1];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = inflater.Read(buffer, read, buffer.Length - read)) > 0) read += n;
        if (read != historyLength + uncompressed) throw new InvalidDataException("bloc MSZIP de taille incohérente");
        output.Write(buffer, historyLength, uncompressed);
    }

    private static void Need(ReadOnlySpan<byte> data, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > data.Length - length) throw new InvalidDataException("cabinet tronqué");
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset)
    {
        Need(data, offset, 2);
        return BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset)
    {
        Need(data, offset, 4);
        return BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    }
}
