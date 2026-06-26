using System.Text;

namespace NanoFramework.Clr.Tool;

/// <summary>
/// A minimal ELF32 reader that also extracts struct field offsets from DWARF 5 debug info, so the
/// firmware manifest can describe not just symbol addresses but the in-memory struct layout — making the
/// profiler version-agnostic (nothing about the nanoCLR layout is hardcoded; it is read from the build).
/// </summary>
internal sealed class ElfImage
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (uint Offset, uint Size)> _sections = new();

    public ElfImage(byte[] data)
    {
        _data = data;
        if (data.Length < 0x34 || data[0] != 0x7F || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F')
        {
            throw new InvalidDataException("not an ELF file");
        }

        if (data[4] != 1 || data[5] != 1)
        {
            throw new InvalidDataException("expected a little-endian ELF32 image");
        }

        uint shoff = U32(0x20);
        ushort shentsize = U16(0x2E);
        ushort shnum = U16(0x30);
        ushort shstrndx = U16(0x32);

        uint shstrOff = U32((int)(shoff + (uint)shstrndx * shentsize) + 0x10);
        for (int i = 0; i < shnum; i++)
        {
            int sh = (int)shoff + (i * shentsize);
            string name = ReadCStr((int)(shstrOff + U32(sh)));
            _sections[name] = (U32(sh + 0x10), U32(sh + 0x14));
        }
    }

    public byte[] Raw => _data;

    public uint U32(int o) => BitConverter.ToUInt32(_data, o);

    public ushort U16(int o) => BitConverter.ToUInt16(_data, o);

    public string ReadCStr(int offset)
    {
        int end = offset;
        while (end < _data.Length && _data[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(_data, offset, end - offset);
    }

    public (uint Offset, uint Size)? Section(string name) =>
        _sections.TryGetValue(name, out (uint, uint) s) ? s : null;

    public readonly record struct Symbol(string Name, uint Value, uint Size);

    // The ELF .symtab — symbol name → address/size, used for the manifest's symbol addresses.
    public IEnumerable<Symbol> Symbols()
    {
        if (Section(".symtab") is not { } symtab || Section(".strtab") is not { } strtab)
        {
            yield break;
        }

        for (uint o = 0; o + 16 <= symtab.Size; o += 16)
        {
            int s = (int)(symtab.Offset + o);
            uint nameIdx = U32(s);
            if (nameIdx == 0)
            {
                continue;
            }

            string name = ReadCStr((int)(strtab.Offset + nameIdx));
            if (name.Length > 0)
            {
                yield return new Symbol(name, U32(s + 4), U32(s + 8));
            }
        }
    }
}

/// <summary>
/// Reads struct field offsets from DWARF (v4/v5) debug info: <c>"StructName.member" → byte offset</c>,
/// plus <c>"StructName" → byte size</c>. Lets the manifest carry the nanoCLR's in-memory layout so the
/// profiler reads it from the firmware instead of hardcoding version-specific offsets.
/// </summary>
internal static class DwarfStructs
{
    private const int TagStructureType = 0x13, TagUnionType = 0x17, TagMember = 0x0d;
    private const int AtName = 0x03, AtByteSize = 0x0b, AtDataMemberLocation = 0x38;
    private const int FormImplicitConst = 0x21, FormIndirect = 0x16;

    private readonly record struct Abbrev(int Tag, bool HasChildren, List<(int Attr, int Form, long Implicit)> Attrs);

    public static Dictionary<string, int> ReadLayouts(ElfImage elf)
    {
        var result = new Dictionary<string, int>();
        if (elf.Section(".debug_info") is not { } info || elf.Section(".debug_abbrev") is not { } abbrevSec)
        {
            return result;
        }

        (uint Offset, uint Size)? strSec = elf.Section(".debug_str");
        (uint Offset, uint Size)? lineStrSec = elf.Section(".debug_line_str");
        byte[] d = elf.Raw;

        int p = (int)info.Offset;
        int infoEnd = (int)(info.Offset + info.Size);
        while (p + 4 <= infoEnd)
        {
            uint unitLength = BitConverter.ToUInt32(d, p);
            p += 4;
            int cuEnd = p + (int)unitLength;
            ushort version = BitConverter.ToUInt16(d, p);
            p += 2;

            uint abbrevOffset;
            byte addressSize;
            if (version >= 5)
            {
                p += 1; // unit_type
                addressSize = d[p];
                p += 1;
                abbrevOffset = BitConverter.ToUInt32(d, p);
                p += 4;
            }
            else
            {
                abbrevOffset = BitConverter.ToUInt32(d, p);
                p += 4;
                addressSize = d[p];
                p += 1;
            }

            Dictionary<ulong, Abbrev> abbrevs = ParseAbbrev(d, (int)(abbrevSec.Offset + abbrevOffset));

            // Track the enclosing struct/union name at each tree depth so a member knows its owner.
            var enclosing = new List<string?> { null };
            int depth = 0;
            while (p < cuEnd)
            {
                ulong code = ReadULeb(d, ref p);
                if (code == 0)
                {
                    if (depth > 0)
                    {
                        enclosing.RemoveAt(enclosing.Count - 1);
                        depth--;
                    }

                    continue;
                }

                if (!abbrevs.TryGetValue(code, out Abbrev abbrev))
                {
                    break;
                }

                string? name = null;
                long memberLoc = long.MinValue;
                long byteSize = long.MinValue;
                foreach ((int attr, int form, long implicitVal) in abbrev.Attrs)
                {
                    (long val, string? str) = ReadForm(d, ref p, form, addressSize, implicitVal, strSec, lineStrSec);
                    switch (attr)
                    {
                        case AtName: name = str; break;
                        case AtDataMemberLocation: memberLoc = val; break;
                        case AtByteSize: byteSize = val; break;
                    }
                }

                bool isStruct = abbrev.Tag is TagStructureType or TagUnionType;
                if (abbrev.Tag == TagMember && memberLoc != long.MinValue && name != null && enclosing[depth] != null)
                {
                    result[$"{enclosing[depth]}.{name}"] = (int)memberLoc;
                }
                else if (isStruct && name != null && byteSize != long.MinValue)
                {
                    result[name] = (int)byteSize;
                }

                if (abbrev.HasChildren)
                {
                    enclosing.Add(isStruct ? name : null);
                    depth++;
                }
            }

            p = cuEnd;
        }

        return result;
    }

    private static Dictionary<ulong, Abbrev> ParseAbbrev(byte[] d, int start)
    {
        var table = new Dictionary<ulong, Abbrev>();
        int p = start;
        while (true)
        {
            ulong code = ReadULeb(d, ref p);
            if (code == 0)
            {
                break;
            }

            int tag = (int)ReadULeb(d, ref p);
            bool hasChildren = d[p++] != 0;
            var attrs = new List<(int, int, long)>();
            while (true)
            {
                int attr = (int)ReadULeb(d, ref p);
                int form = (int)ReadULeb(d, ref p);
                long impl = form == FormImplicitConst ? ReadSleb(d, ref p) : 0;
                if (attr == 0 && form == 0)
                {
                    break;
                }

                attrs.Add((attr, form, impl));
            }

            table[code] = new Abbrev(tag, hasChildren, attrs);
        }

        return table;
    }

    private static (long Value, string? Str) ReadForm(byte[] d, ref int p, int form, byte addrSize, long implicitVal,
        (uint Offset, uint Size)? strSec, (uint Offset, uint Size)? lineStrSec)
    {
        switch (form)
        {
            case 0x01: { long v = addrSize == 8 ? (long)BitConverter.ToUInt64(d, p) : BitConverter.ToUInt32(d, p); p += addrSize; return (v, null); } // addr
            case 0x0b: return (d[p++], null);                                              // data1
            case 0x05: { long v = BitConverter.ToUInt16(d, p); p += 2; return (v, null); } // data2
            case 0x06: { long v = BitConverter.ToUInt32(d, p); p += 4; return (v, null); } // data4
            case 0x07: { long v = (long)BitConverter.ToUInt64(d, p); p += 8; return (v, null); } // data8
            case 0x1e: p += 16; return (0, null);                                          // data16
            case 0x0f: return ((long)ReadULeb(d, ref p), null);                            // udata
            case 0x0d: return (ReadSleb(d, ref p), null);                                  // sdata
            case 0x0c: return (d[p++], null);                                              // flag
            case 0x19: return (1, null);                                                   // flag_present
            case FormImplicitConst: return (implicitVal, null);
            case 0x08: { int s = p; while (d[p] != 0) { p++; } p++; return (0, Encoding.ASCII.GetString(d, s, p - 1 - s)); } // string
            case 0x0e: { uint off = BitConverter.ToUInt32(d, p); p += 4; return (0, ReadStr(d, strSec, off)); }     // strp
            case 0x1f: { uint off = BitConverter.ToUInt32(d, p); p += 4; return (0, ReadStr(d, lineStrSec, off)); } // line_strp
            case 0x1a: ReadULeb(d, ref p); return (0, null);                               // strx (indexed — name left unresolved)
            case 0x25: p += 1; return (0, null);                                           // strx1
            case 0x26: p += 2; return (0, null);                                           // strx2
            case 0x27: p += 3; return (0, null);                                           // strx3
            case 0x28: p += 4; return (0, null);                                           // strx4
            case 0x11: p += 1; return (0, null);                                           // ref1
            case 0x12: p += 2; return (0, null);                                           // ref2
            case 0x13: p += 4; return (0, null);                                           // ref4
            case 0x14: p += 8; return (0, null);                                           // ref8
            case 0x15: ReadULeb(d, ref p); return (0, null);                               // ref_udata
            case 0x10: p += 4; return (0, null);                                           // ref_addr (DWARF32)
            case 0x17: p += 4; return (0, null);                                           // sec_offset (DWARF32)
            case 0x18: { ulong len = ReadULeb(d, ref p); p += (int)len; return (0, null); } // exprloc
            case 0x09: { ulong len = ReadULeb(d, ref p); p += (int)len; return (0, null); } // block
            case 0x0a: { int len = d[p++]; p += len; return (0, null); }                   // block1
            case 0x03: { int len = BitConverter.ToUInt16(d, p); p += 2 + len; return (0, null); } // block2
            case 0x04: { int len = (int)BitConverter.ToUInt32(d, p); p += 4 + len; return (0, null); } // block4
            case 0x1b: ReadULeb(d, ref p); return (0, null);                               // addrx
            case 0x29: p += 1; return (0, null);                                           // addrx1
            case 0x2a: p += 2; return (0, null);                                           // addrx2
            case 0x2b: p += 3; return (0, null);                                           // addrx3
            case 0x2c: p += 4; return (0, null);                                           // addrx4
            case 0x22: ReadULeb(d, ref p); return (0, null);                               // loclistx
            case 0x23: ReadULeb(d, ref p); return (0, null);                               // rnglistx
            case FormIndirect: { ulong f = ReadULeb(d, ref p); return ReadForm(d, ref p, (int)f, addrSize, implicitVal, strSec, lineStrSec); }
            default: throw new InvalidDataException($"unhandled DWARF form 0x{form:x}");
        }
    }

    private static string? ReadStr(byte[] d, (uint Offset, uint Size)? sec, uint off)
    {
        if (sec is not { } s || off >= s.Size)
        {
            return null;
        }

        int p = (int)(s.Offset + off);
        int e = p;
        while (e < d.Length && d[e] != 0)
        {
            e++;
        }

        return Encoding.ASCII.GetString(d, p, e - p);
    }

    private static ulong ReadULeb(byte[] d, ref int p)
    {
        ulong result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = d[p++];
            result |= (ulong)(b & 0x7f) << shift;
            shift += 7;
        }
        while ((b & 0x80) != 0);

        return result;
    }

    private static long ReadSleb(byte[] d, ref int p)
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = d[p++];
            result |= (long)(b & 0x7f) << shift;
            shift += 7;
        }
        while ((b & 0x80) != 0);

        if (shift < 64 && (b & 0x40) != 0)
        {
            result |= -(1L << shift);
        }

        return result;
    }
}
