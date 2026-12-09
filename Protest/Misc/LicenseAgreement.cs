using System.IO;

namespace Protest;

internal static class LicenseAgreement {
    private const string LICENSE_URL = "https://www.gnu.org/licenses/gpl-3.0.html";

    //Returns true only on an explicit yes. End of input (no interactive console) counts as a no.
    internal static bool Prompt(TextReader input, TextWriter output) {
        output.WriteLine();
        output.WriteLine("Pro-test is licensed under the GNU General Public License v3.");
        output.WriteLine();
        output.WriteLine("  This program is free software: you can redistribute it and/or modify");
        output.WriteLine("  it under the terms of the GNU General Public License as published by");
        output.WriteLine("  the Free Software Foundation, either version 3 of the License, or");
        output.WriteLine("  (at your option) any later version.");
        output.WriteLine();
        output.WriteLine("  This program is distributed in the hope that it will be useful,");
        output.WriteLine("  but WITHOUT ANY WARRANTY; without even the implied warranty of");
        output.WriteLine("  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the");
        output.WriteLine("  GNU General Public License for more details.");
        output.WriteLine();
        output.WriteLine($"  {LICENSE_URL}");
        output.WriteLine();

        while (true) {
            output.Write("Do you accept the license agreement? [y]es, [n]o, [v]iew full text: ");
            output.Flush();

            string answer = input.ReadLine();
            if (answer is null) {
                output.WriteLine();
                return false;
            }

            switch (answer.Trim().ToLowerInvariant()) {
            case "y":
            case "yes":
                output.WriteLine();
                return true;

            case "n":
            case "no":
                output.WriteLine();
                return false;

            case "v":
            case "view":
                output.WriteLine();
                output.WriteLine(GetFullText());
                output.WriteLine();
                break;
            }
        }
    }

    private static string GetFullText() {
        using Stream stream = typeof(LicenseAgreement).Assembly.GetManifestResourceStream("LICENSE");
        if (stream is null) {
            return $"The full license text is available at {LICENSE_URL}";
        }

        using StreamReader reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
