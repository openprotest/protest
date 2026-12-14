using System.Text.RegularExpressions;

namespace Protest.Ares;

//OpenAI and Google do not say what a model takes, so tables say it, and a table of model names falls behind every release.
//Instead, a table lists the versions of a family where something changed, and a model takes the value of the newest one at or before
//its own version: gpt-6.4-astra takes gpt-6.3-astra's until a line of its own says otherwise, while gpt-4.1 takes none of gpt-5's.
//An id without a version, as gpt-4o, is matched whole.
internal static partial class Core {

    //gpt-6.3-astra is the family gpt-*-astra, version 6.3. o4-mini is o*-mini 4. gemini-3.1-flash-lite is gemini-*-flash-lite 3.1.
    private readonly record struct ModelFamily(string Name, int Major, int Minor);

    [GeneratedRegex(@"^(?<prefix>[a-z]+-?)(?<major>\d+)(?:\.(?<minor>\d+))?(?<suffix>(?:-[a-z][a-z0-9]*)*)$")]
    private static partial Regex VersionedModel();

    [GeneratedRegex(@"-\d{4}-\d{2}-\d{2}$")]
    private static partial Regex ModelSnapshotSuffix();

    //Google's preview, experimental and latest tags, with their dates.
    [GeneratedRegex(@"-(?:preview|exp|latest)(?:-\d{2}-\d{2,4}|-\d{4})?$")]
    private static partial Regex ModelTagSuffix();

    //The model a snapshot, a tagged release, or Google's "models/" id is of.
    private static string BaseModel(string model) {
        string name = model.StartsWith("models/", StringComparison.Ordinal) ? model["models/".Length..] : model;
        return ModelTagSuffix().Replace(ModelSnapshotSuffix().Replace(name, String.Empty), String.Empty);
    }

    private static ModelFamily? FamilyOf(string name) {
        Match match = VersionedModel().Match(name);
        if (!match.Success || !Int32.TryParse(match.Groups["major"].Value, out int major)) return null;

        int minor = 0;
        if (match.Groups["minor"].Success && !Int32.TryParse(match.Groups["minor"].Value, out minor)) return null;

        return new ModelFamily($"{match.Groups["prefix"].Value}*{match.Groups["suffix"].Value}", major, minor);
    }

    //A model's value in a table of changes: its own line, or else the newest line of its family at or before its version.
    private static T Inherit<T>(string model, (string Model, T Value)[] changes, T unknown) {
        string name = BaseModel(model);
        ModelFamily? family = FamilyOf(name);

        ModelFamily? found = null;
        T value = unknown;

        foreach ((string Model, T Value) change in changes) {
            string changed = BaseModel(change.Model);
            if (changed == name) return change.Value;

            if (family is not ModelFamily wanted || FamilyOf(changed) is not ModelFamily known || known.Name != wanted.Name) continue;
            if ((known.Major, known.Minor).CompareTo((wanted.Major, wanted.Minor)) > 0) continue;
            if (found is ModelFamily newest && (known.Major, known.Minor).CompareTo((newest.Major, newest.Minor)) <= 0) continue;

            found = known;
            value = change.Value;
        }

        return value;
    }
}
