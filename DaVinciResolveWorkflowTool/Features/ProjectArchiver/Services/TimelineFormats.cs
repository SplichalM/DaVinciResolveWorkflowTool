using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class TimelineFormats
{
    // Only the observed 16-byte Resolve layout is supported. These bounds are
    // sanity checks on decoded values, not limits advertised by Resolve.
    public static (string[] Resolutions, string[] Rates) Read(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT s.Resolution, s.FrameRate
            FROM Sm2Timeline AS t
            JOIN Sm2Sequence AS s ON t.Sequence = s.Sm2Sequence_id
            """;
        using var rows = command.ExecuteReader();
        var resolutions = new SortedSet<(long Width, long Height)>();
        var rates = new SortedSet<double>();
        while (rows.Read())
        {
            if (rows[0] is byte[] { Length: 16 } dimensions)
            {
                var width = BinaryPrimitives.ReadInt64BigEndian(dimensions);
                var height = BinaryPrimitives.ReadInt64BigEndian(dimensions.AsSpan(8));
                if (width is >= 1 and <= 32768 && height is >= 1 and <= 32768)
                    resolutions.Add((width, height));
            }

            if (rows[1] is byte[] { Length: 16 } rate &&
                BinaryPrimitives.ReadUInt64LittleEndian(rate.AsSpan(8)) == 0)
            {
                var fps = BinaryPrimitives.ReadDoubleLittleEndian(rate);
                if (fps is >= 1 and <= 1000) rates.Add(fps);
            }
        }
        return (resolutions.Select(r => $"{r.Width} × {r.Height}").ToArray(),
            rates.Select(r => r.ToString(CultureInfo.InvariantCulture)).ToArray());
    }
}
