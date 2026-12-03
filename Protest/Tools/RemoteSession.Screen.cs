using System.Collections.Generic;
using System.Text;

namespace Protest.Tools;

internal static partial class RemoteSession {
    //The text as a terminal shows it. Shells draw over what they printed: PSReadLine moves the cursor back to where the input starts
    //and writes the whole line again on every key, which a remote shell's echo brings in pieces, readline backs over it, and a progress
    //bar returns to the start of its line. With the escape sequences only left out, each of those would stay as text of its own, so the
    //text is laid out on a screen of cols by rows as a terminal does, with what scrolls off kept above it, and read back from it.
    //Sequences that neither move the cursor nor erase, such as colors, and the other control characters are left out, and so are the
    //blanks a terminal shows nothing in: at the end of a line, and left of where the text starts, see Screen.BLANK.
    internal static string PlainText(string text, int cols = Terminal.DEFAULT_COLS, int rows = Terminal.DEFAULT_ROWS) {
        Screen screen = new Screen(Math.Max(1, cols), Math.Max(1, rows));
        screen.Write(text ?? String.Empty);
        return screen.ToString();
    }

    private sealed class Screen(int cols, int rows) {
        //A cell nothing was written to, or that was erased. Blank on the screen, it reads as a space between text, and as nothing at the end of
        //a line, where a terminal shows nothing either, or at the start of the text: there, left of where the text starts, the screen shows
        //what came before it, such as the prompt a shell echoes the input after, which it does not hold.
        private const char BLANK = '\0';

        private readonly List<StringBuilder> lines = [new StringBuilder()];
        private readonly List<bool> wrapped = [false]; //a line the one above it ran on into: one line of text with it
        private int row, col; //col is cols when a line is full and the next character starts a new one
        private int savedRow, savedCol;

        //The line at the top of the screen. The text can start anywhere on it, so it is not known until a sequence names a row,
        //which is taken to be the row the cursor is on, as a shell redrawing its line names it. Lines above the text, which it can
        //still name, are left out.
        private int? top;

        public void Write(string text) {
            for (int i = 0; i < text.Length; i++) {
                char c = text[i];
                switch (c) {
                    case '\x1B': i = Escape(text, i); break;
                    case '\r':   col = 0; break;
                    case '\n':   LineFeed(); col = 0; break; //output that is not from a terminal ends its lines with a line feed alone
                    case '\b':   col = Math.Max(0, Math.Min(col, cols - 1) - 1); break;
                    case '\t':   col = Math.Min((Math.Min(col, cols - 1) / 8 + 1) * 8, cols - 1); break;
                    default:     if (!Char.IsControl(c)) Put(c); break;
                }
            }
        }

        //Rows a line ran on into are one line of text with it, so only the end of the whole line is trimmed.
        public override string ToString() {
            StringBuilder text = new StringBuilder();
            StringBuilder line = new StringBuilder();
            bool first = true;
            for (int i = 0; i < lines.Count; i++) {
                line.Append(lines[i]);
                if (i + 1 < lines.Count && wrapped[i + 1]) continue;

                string plain = first ? line.ToString().TrimStart(BLANK) : line.ToString();
                first = false;
                text.Append(plain.TrimEnd(BLANK, ' ').Replace(BLANK, ' '));
                if (i + 1 < lines.Count) text.Append('\n');
                line.Clear();
            }
            return text.ToString();
        }

        private StringBuilder Line => row >= 0 && row < lines.Count ? lines[row] : null;

        private void Put(char c) {
            if (col >= cols) {
                LineFeed();
                if (row >= 0) wrapped[row] = true;
                col = 0;
            }

            if (Line is StringBuilder line) {
                if (line.Length < col) line.Append(BLANK, col - line.Length);
                if (col < line.Length) line[col] = c;
                else line.Append(c);
            }
            col++;
        }

        private void LineFeed() {
            row++;
            Reach(row);
            if (top is int first && row > first + rows - 1) top = row - rows + 1; //the screen scrolls
        }

        private void Reach(int index) {
            while (lines.Count <= index) {
                lines.Add(new StringBuilder());
                wrapped.Add(false);
            }
        }

        //Rows are counted from 1, at the top of the screen.
        private void MoveToRow(int screenRow) {
            screenRow = Math.Clamp(screenRow, 1, rows);
            top ??= row - (screenRow - 1);
            row = top.Value + screenRow - 1;
            Reach(row);
        }

        private int Bottom => top is int first ? first + rows - 1 : Int32.MaxValue;

        //Returns the index of the sequence's last character.
        private int Escape(string text, int start) {
            if (start + 1 >= text.Length) return start;

            switch (text[start + 1]) {
                case '[': return ControlSequence(text, start + 2);
                case ']': case 'P': case 'X': case '^': case '_': return StringEnd(text, start + 2); //a title, or another string
                case '7': savedRow = row; savedCol = col; return start + 1;
                case '8': row = savedRow; col = savedCol; Reach(row); return start + 1;
                case 'D': LineFeed(); return start + 1;
                case 'E': LineFeed(); col = 0; return start + 1;
                case 'M': row = Math.Max(row - 1, top ?? Int32.MinValue); return start + 1;
            }

            int end = start + 1;
            while (end < text.Length && text[end] is >= ' ' and <= '/') end++; //intermediate characters, then the final one
            return Math.Min(end, text.Length - 1);
        }

        //A string ends with BEL or ST. One cut off at the end of the text is left out to its end.
        private static int StringEnd(string text, int start) {
            for (int i = start; i < text.Length; i++) {
                if (text[i] == '\x07') return i;
                if (text[i] == '\x1B' && i + 1 < text.Length && text[i + 1] == '\\') return i + 1;
            }
            return text.Length - 1;
        }

        private int ControlSequence(string text, int start) {
            int i = start;
            while (i < text.Length && text[i] is >= '0' and <= '?') i++;
            int parametersEnd = i;
            while (i < text.Length && text[i] is >= ' ' and <= '/') i++;

            if (i >= text.Length) return text.Length - 1;
            if (text[i] is < '@' or > '~') return i - 1; //not a sequence: what follows is text

            //private sequences, such as hiding the cursor, and ones with intermediate characters change nothing on the screen here
            string parameters = text[start..parametersEnd];
            if (parametersEnd == i && (parameters.Length == 0 || parameters[0] is >= '0' and <= ';')) {
                Apply(text[i], parameters.Split(';'));
            }
            return i;
        }

        private void Apply(char final, string[] parameters) {
            int Value(int index, int fallback) =>
                index < parameters.Length && Int32.TryParse(parameters[index].Split(':')[0], out int value) ? value : fallback;
            int Count(int index) => Math.Max(1, Value(index, 1));

            switch (final) {
            case 'A': row = Math.Max(row - Count(0), top ?? Int32.MinValue); break;
            case 'B': row = Math.Min(row + Count(0), Bottom); Reach(row); break;
            case 'C': col = Math.Min(Math.Min(col, cols - 1) + Count(0), cols - 1); break;
            case 'D': col = Math.Max(Math.Min(col, cols - 1) - Count(0), 0); break;
            case 'E': row = Math.Min(row + Count(0), Bottom); Reach(row); col = 0; break;
            case 'F': row = Math.Max(row - Count(0), top ?? Int32.MinValue); col = 0; break;
            case 'G': case '`': col = Math.Min(Count(0), cols) - 1; break;
            case 'H': case 'f': MoveToRow(Count(0)); col = Math.Min(Count(1), cols) - 1; break;
            case 'd': MoveToRow(Count(0)); break;
            case 'K': EraseInLine(Value(0, 0)); break;
            case 'J': EraseInDisplay(Value(0, 0)); break;
            case 'X':
                if (Line is StringBuilder erased) {
                    for (int i = col; i < Math.Min(col + Count(0), erased.Length); i++) erased[i] = BLANK;
                }
                break;
            case 'P':
                if (Line is StringBuilder deleted && col < deleted.Length) deleted.Remove(col, Math.Min(Count(0), deleted.Length - col));
                break;
            case '@':
                if (Line is StringBuilder inserted && col < inserted.Length) inserted.Insert(col, BLANK.ToString(), Count(0));
                break;
            case 's': savedRow = row; savedCol = col; break;
            case 'u': row = savedRow; col = savedCol; Reach(row); break;
            }
        }

        private void EraseInLine(int mode) {
            if (Line is not StringBuilder line) return;
            switch (mode) {
            case 0: if (col < line.Length) line.Length = col; break;
            case 1: for (int i = 0; i <= Math.Min(col, line.Length - 1); i++) line[i] = BLANK; break;
            case 2: line.Clear(); break;
            }
        }

        //Clearing the screen keeps what it showed above it, as a terminal's scrollback does, rather than leaving it out of the text.
        private void EraseInDisplay(int mode) {
            switch (mode) {
            case 0:
                EraseInLine(0);
                if (row >= 0 && row + 1 < lines.Count) {
                    lines.RemoveRange(row + 1, lines.Count - row - 1);
                    wrapped.RemoveRange(row + 1, wrapped.Count - row - 1);
                }
                break;
            case 2: //the new screen starts below the last line with text
                int onScreen = top is int first ? Math.Max(0, row - first) : 0;
                int last = lines.FindLastIndex(line => line.Length > 0);
                lines.RemoveRange(last + 1, lines.Count - last - 1);
                wrapped.RemoveRange(last + 1, wrapped.Count - last - 1);
                top = last + 1;
                row = top.Value + onScreen;
                Reach(row);
                break;
            }
        }
    }
}
