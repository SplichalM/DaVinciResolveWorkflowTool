using System;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using Avalonia.Media.Imaging;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class ProjectThumbnail
{
    public static Bitmap[] Read(SqliteConnection db, CancellationToken token)
    {
        var images = new List<Bitmap>();
        try
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT t.Buffer FROM BtThumnail_SM_Project m
                JOIN BtThumnail t ON m.DbAssociate=t.BtThumnail_id
                JOIN SM_Project p ON m.DbOwner=p.SM_Project_id
                WHERE m.DbPropertyName='Thumbnails' AND t.SM_Project_id=p.SM_Project_id
                  AND typeof(t.Buffer)='blob' AND length(t.Buffer) BETWEEN 4 AND 2097152
                  AND t.ImgWidth BETWEEN 1 AND 2048 AND t.ImgHeight BETWEEN 1 AND 2048
                ORDER BY m.DbIndex
                """;
            using var rows = command.ExecuteReader();
            while (!token.IsCancellationRequested && rows.Read())
            {
                var bytes = (byte[])rows[0];
                if (!ValidDimensions(bytes)) continue;
                try { using var stream = new MemoryStream(bytes, false); images.Add(new Bitmap(stream)); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            }
        }
        catch (SqliteException) { }
        return images.ToArray();
    }

    private static bool ValidDimensions(byte[] b)
    {
        if (b.Length < 4 || b[0] != 255 || b[1] != 216 || b[^2] != 255 || b[^1] != 217) return false;
        int p = 2;
        while (p + 3 < b.Length)
        {
            if (b[p++] != 255) return false;
            while (p < b.Length && b[p] == 255) p++;
            if (p >= b.Length) return false;
            int marker = b[p++];
            if (marker is 0xd9 or 0xda) return false;
            if (marker is 0x01 or >= 0xd0 and <= 0xd7) continue;
            if (p + 2 > b.Length) return false;
            int length = b[p] * 256 + b[p + 1];
            if (length < 2 || length > b.Length - p) return false;
            if (marker is >= 0xc0 and <= 0xc3 or >= 0xc5 and <= 0xc7 or >= 0xc9 and <= 0xcb or >= 0xcd and <= 0xcf)
            {
                if (length < 8) return false;
                int height = b[p + 3] * 256 + b[p + 4], width = b[p + 5] * 256 + b[p + 6];
                return width is > 0 and <= 2048 && height is > 0 and <= 2048;
            }
            p += length;
        }
        return false;
    }
}
