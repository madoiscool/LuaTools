/*
 * ALTERED for LuaTools from gibbed/SteamAchievementManager @ de8b71048a0c (zlib licence, below).
 * Changes: #nullable disable for this project's nullable context; Int64 (0x0A) support; WriteAsBinary/SaveAsBinary added so files can be written back.
 */
/* Copyright (c) 2024 Rick (rick 'at' gibbed 'dot' us)
 *
 * This software is provided 'as-is', without any express or implied
 * warranty. In no event will the authors be held liable for any damages
 * arising from the use of this software.
 *
 * Permission is granted to anyone to use this software for any purpose,
 * including commercial applications, and to alter it and redistribute it
 * freely, subject to the following restrictions:
 *
 * 1. The origin of this software must not be misrepresented; you must not
 *    claim that you wrote the original software. If you use this software
 *    in a product, an acknowledgment in the product documentation would
 *    be appreciated but is not required.
 *
 * 2. Altered source versions must be plainly marked as such, and must not
 *    be misrepresented as being the original software.
 *
 * 3. This notice may not be removed or altered from any source
 *    distribution.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

#nullable disable

namespace SAM.Game
{
    internal class KeyValue
    {
        private static readonly KeyValue _Invalid = new();
        public string Name = "<root>";
        public KeyValueType Type = KeyValueType.None;
        public object Value;
        public bool Valid;

        public List<KeyValue> Children = null;

        public KeyValue this[string key]
        {
            get
            {
                if (this.Children == null)
                {
                    return _Invalid;
                }

                var child = this.Children.SingleOrDefault(
                    c => string.Compare(c.Name, key, StringComparison.InvariantCultureIgnoreCase) == 0);

                if (child == null)
                {
                    return _Invalid;
                }

                return child;
            }
        }

        public string AsString(string defaultValue)
        {
            if (this.Valid == false)
            {
                return defaultValue;
            }

            if (this.Value == null)
            {
                return defaultValue;
            }

            return this.Value.ToString();
        }

        public int AsInteger(int defaultValue)
        {
            if (this.Valid == false)
            {
                return defaultValue;
            }

            switch (this.Type)
            {
                case KeyValueType.String:
                case KeyValueType.WideString:
                {
                    return int.TryParse((string)this.Value, out int value) == false
                        ? defaultValue
                        : value;
                }

                case KeyValueType.Int32:
                {
                    return (int)this.Value;
                }

                case KeyValueType.Float32:
                {
                    return (int)((float)this.Value);
                }

                case KeyValueType.UInt64:
                {
                    return (int)((ulong)this.Value & 0xFFFFFFFF);
                }
            }

            return defaultValue;
        }

        public float AsFloat(float defaultValue)
        {
            if (this.Valid == false)
            {
                return defaultValue;
            }

            switch (this.Type)
            {
                case KeyValueType.String:
                case KeyValueType.WideString:
                {
                    return float.TryParse((string)this.Value, out float value) == false
                        ? defaultValue
                        : value;
                }

                case KeyValueType.Int32:
                {
                    return (int)this.Value;
                }

                case KeyValueType.Float32:
                {
                    return (float)this.Value;
                }

                case KeyValueType.UInt64:
                {
                    return (ulong)this.Value & 0xFFFFFFFF;
                }
            }

            return defaultValue;
        }

        public bool AsBoolean(bool defaultValue)
        {
            if (this.Valid == false)
            {
                return defaultValue;
            }

            switch (this.Type)
            {
                case KeyValueType.String:
                case KeyValueType.WideString:
                {
                    return int.TryParse((string)this.Value, out int value) == false
                        ? defaultValue
                        : value != 0;
                }

                case KeyValueType.Int32:
                {
                    return ((int)this.Value) != 0;
                }

                case KeyValueType.Float32:
                {
                    return ((int)((float)this.Value)) != 0;
                }

                case KeyValueType.UInt64:
                {
                    return ((ulong)this.Value) != 0;
                }
            }

            return defaultValue;
        }

        public override string ToString()
        {
            if (this.Valid == false)
            {
                return "<invalid>";
            }

            if (this.Type == KeyValueType.None)
            {
                return this.Name;
            }

            return $"{this.Name} = {this.Value}";
        }

        // ── LuaTools additions: write support ────────────────────────────────────────────────────
        // The exact inverse of ReadAsBinary, so a file read then written comes back byte-identical
        // (proven against every stats file on a real machine by the round-trip test). Steam owns these
        // files; anything the reader kept, the writer must put back unchanged.

        /// <summary>Direct child by exact name, or null. Unlike the indexer, never throws on duplicates
        /// and never returns the shared invalid sentinel (which must not be mutated).</summary>
        public KeyValue Find(string name) =>
            this.Children?.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));

        public void WriteAsBinary(Stream output)
        {
            foreach (var child in this.Children ?? new List<KeyValue>())
            {
                output.WriteByte((byte)child.Type);
                WriteString(output, child.Name);

                switch (child.Type)
                {
                    case KeyValueType.None:
                        child.WriteAsBinary(output); // children + its own End
                        continue;
                    case KeyValueType.String:
                        WriteString(output, (string)child.Value);
                        break;
                    case KeyValueType.Int32:
                        output.Write(BitConverter.GetBytes(Convert.ToInt32(child.Value)));
                        break;
                    case KeyValueType.Float32:
                        output.Write(BitConverter.GetBytes(Convert.ToSingle(child.Value)));
                        break;
                    case KeyValueType.Color:
                    case KeyValueType.Pointer:
                        output.Write(BitConverter.GetBytes(Convert.ToUInt32(child.Value)));
                        break;
                    case KeyValueType.UInt64:
                        output.Write(BitConverter.GetBytes(Convert.ToUInt64(child.Value)));
                        break;
                    case KeyValueType.Int64:
                        output.Write(BitConverter.GetBytes(Convert.ToInt64(child.Value)));
                        break;
                    default:
                        throw new FormatException($"cannot write {child.Type}");
                }
            }
            output.WriteByte((byte)KeyValueType.End);
        }

        /// <summary>Write atomically: a temp file then a replace, so a crash mid-write can never leave
        /// Steam a truncated stats file.</summary>
        public void SaveAsBinary(string path)
        {
            string tmp = path + ".tmp";
            using (var output = File.Create(tmp))
            {
                this.WriteAsBinary(output);
            }
            File.Move(tmp, path, overwrite: true);
        }

        private static void WriteString(Stream output, string value)
        {
            output.Write(System.Text.Encoding.UTF8.GetBytes(value ?? ""));
            output.WriteByte(0);
        }

        public static KeyValue LoadAsBinary(string path)
        {
            if (File.Exists(path) == false)
            {
                return null;
            }

            try
            {
                using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    KeyValue kv = new();
                    if (kv.ReadAsBinary(input) == false)
                    {
                        return null;
                    }
                    return kv;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        public bool ReadAsBinary(Stream input)
        {
            this.Children = new();
            try
            {
                while (true)
                {
                    var type = (KeyValueType)input.ReadValueU8();

                    if (type == KeyValueType.End)
                    {
                        break;
                    }

                    KeyValue current = new()
                    {
                        Type = type,
                        Name = input.ReadStringUnicode(),
                    };

                    switch (type)
                    {
                        case KeyValueType.None:
                        {
                            current.ReadAsBinary(input);
                            break;
                        }

                        case KeyValueType.String:
                        {
                            current.Valid = true;
                            current.Value = input.ReadStringUnicode();
                            break;
                        }

                        case KeyValueType.WideString:
                        {
                            throw new FormatException("wstring is unsupported");
                        }

                        case KeyValueType.Int32:
                        {
                            current.Valid = true;
                            current.Value = input.ReadValueS32();
                            break;
                        }

                        case KeyValueType.UInt64:
                        {
                            current.Valid = true;
                            current.Value = input.ReadValueU64();
                            break;
                        }

                        case KeyValueType.Int64:
                        {
                            current.Valid = true;
                            current.Value = input.ReadValueS64();
                            break;
                        }

                        case KeyValueType.Float32:
                        {
                            current.Valid = true;
                            current.Value = input.ReadValueF32();
                            break;
                        }

                        case KeyValueType.Color:
                        {
                            current.Valid = true;
                            current.Value = input.ReadValueU32();
                            break;
                        }

                        case KeyValueType.Pointer:
                        {
                            current.Valid = true;
                            current.Value = input.ReadValueU32();
                            break;
                        }

                        default:
                        {
                            throw new FormatException();
                        }
                    }

                    if (input.Position >= input.Length)
                    {
                        throw new FormatException();
                    }

                    this.Children.Add(current);
                }

                this.Valid = true;
                return input.Position == input.Length;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
