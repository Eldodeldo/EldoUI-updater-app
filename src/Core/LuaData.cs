// Reads and writes the game's plain Lua data files (saved settings, and the data file of EldoUI's aura updates).
// Reading takes assignments of plain values only; nothing is ever run. Tables become Dictionary<string, object>
// with their text keys (entries without a text key are left out), numbers double, and nil null.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace EldoUI.Updater.Core
{
	public static class LuaData
	{
		/// <summary>The values a file assigns: "Name = value" lines. Throws FormatException for anything else.</summary>
		public static Dictionary<string, object> Parse(string text)
		{
			if (text == null) throw new ArgumentNullException(nameof(text));
			return new Reader(text).ReadFile();
		}

		/// <summary>
		/// A text as a quoted Lua string. Every byte outside plain letters, digits and spaces is written as its
		/// three-digit number, so no text can end the string or start code, whatever it holds.
		/// </summary>
		public static string Quote(string text)
		{
			var sb = new StringBuilder("\"");
			foreach (byte b in new UTF8Encoding(false).GetBytes(text ?? ""))
			{
				if ((b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9') || b == ' ') sb.Append((char)b);
				else sb.Append('\\').Append(b.ToString("000", CultureInfo.InvariantCulture));
			}
			return sb.Append('"').ToString();
		}

		sealed class Reader
		{
			readonly string _s;
			int _i;
			const int MaxDepth = 32;

			public Reader(string s) { _s = s; }

			public Dictionary<string, object> ReadFile()
			{
				var file = new Dictionary<string, object>(StringComparer.Ordinal);
				while (true)
				{
					Skip();
					if (_i >= _s.Length) return file;
					string name = ReadName();
					Skip();
					Take('=');
					Skip();
					file[name] = ReadValue(0);
					Skip();
					if (_i < _s.Length && _s[_i] == ';') _i++;
				}
			}

			/// <summary>Skips spaces and comments.</summary>
			void Skip()
			{
				while (_i < _s.Length)
				{
					char c = _s[_i];
					if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\uFEFF') _i++;
					else if (c == '-' && _i + 1 < _s.Length && _s[_i + 1] == '-')
					{
						if (string.CompareOrdinal(_s, _i, "--[[", 0, 4) == 0 || string.CompareOrdinal(_s, _i, "--[=", 0, 4) == 0)
							throw new FormatException("Long comments are not read.");
						while (_i < _s.Length && _s[_i] != '\n') _i++;
					}
					else return;
				}
			}

			void Take(char c)
			{
				if (_i >= _s.Length || _s[_i] != c) throw new FormatException("Expected '" + c + "' in the Lua data.");
				_i++;
			}

			static bool IsNameChar(char c, bool first)
			{
				return c == '_' || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (!first && c >= '0' && c <= '9');
			}

			string ReadName()
			{
				int start = _i;
				while (_i < _s.Length && IsNameChar(_s[_i], _i == start)) _i++;
				if (_i == start) throw new FormatException("Expected a name in the Lua data.");
				return _s.Substring(start, _i - start);
			}

			object ReadValue(int depth)
			{
				if (depth > MaxDepth) throw new FormatException("The Lua data is nested too deeply.");
				if (_i >= _s.Length) throw new FormatException("Unexpected end of the Lua data.");
				char c = _s[_i];
				if (c == '{') return ReadTable(depth);
				if (c == '"' || c == '\'') return ReadString(c);
				if (c == '-' || c == '.' || (c >= '0' && c <= '9')) return ReadNumber();
				switch (ReadName())
				{
					case "true": return true;
					case "false": return false;
					case "nil": return null;
					default: throw new FormatException("Only plain values are read from Lua data.");
				}
			}

			Dictionary<string, object> ReadTable(int depth)
			{
				var table = new Dictionary<string, object>(StringComparer.Ordinal);
				Take('{');
				while (true)
				{
					Skip();
					if (_i < _s.Length && _s[_i] == '}') { _i++; return table; }
					string key = null;
					if (_i < _s.Length && _s[_i] == '[')
					{
						_i++;
						Skip();
						key = ReadValue(depth + 1) as string;
						Skip();
						Take(']');
						Skip();
						Take('=');
					}
					else if (_i < _s.Length && IsNameChar(_s[_i], true))
					{
						int start = _i;
						string name = ReadName();
						Skip();
						if (_i < _s.Length && _s[_i] == '=') { _i++; key = name; }
						else _i = start;	// a value without a key: true, false or nil
					}
					Skip();
					object value = ReadValue(depth + 1);
					if (key != null) table[key] = value;
					Skip();
					if (_i < _s.Length && (_s[_i] == ',' || _s[_i] == ';')) { _i++; continue; }
					Take('}');
					return table;
				}
			}

			/// <summary>A quoted string. A byte written as a number becomes the character with that number; the game writes letters as themselves.</summary>
			string ReadString(char quote)
			{
				var sb = new StringBuilder();
				_i++;
				while (true)
				{
					if (_i >= _s.Length) throw new FormatException("A Lua string has no end.");
					char c = _s[_i++];
					if (c == quote) return sb.ToString();
					if (c == '\n') throw new FormatException("A Lua string has no end.");
					if (c != '\\') { sb.Append(c); continue; }
					if (_i >= _s.Length) throw new FormatException("A Lua string has no end.");
					char e = _s[_i++];
					switch (e)
					{
						case 'a': sb.Append('\a'); break;
						case 'b': sb.Append('\b'); break;
						case 'f': sb.Append('\f'); break;
						case 'n': sb.Append('\n'); break;
						case 'r': sb.Append('\r'); break;
						case 't': sb.Append('\t'); break;
						case 'v': sb.Append('\v'); break;
						default:
							if (e < '0' || e > '9') { sb.Append(e); break; }
							int n = e - '0';
							for (int k = 0; k < 2 && _i < _s.Length && _s[_i] >= '0' && _s[_i] <= '9'; k++) n = n * 10 + (_s[_i++] - '0');
							if (n > 255) throw new FormatException("A Lua string has a bad escape.");
							sb.Append((char)n);
							break;
					}
				}
			}

			double ReadNumber()
			{
				int start = _i;
				while (_i < _s.Length && "0123456789.eE+-".IndexOf(_s[_i]) >= 0) _i++;
				double d;
				if (!double.TryParse(_s.Substring(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out d))
					throw new FormatException("Bad number in the Lua data.");
				return d;
			}
		}
	}
}
