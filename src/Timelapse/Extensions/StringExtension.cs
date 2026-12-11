using System.Text.RegularExpressions;

namespace Timelapse.Extensions
{
    public static class StringExtension
    {
        extension(string sourceString)
        {
            // ReSharper disable once UnusedMember.Global
            public string RemoveFromEnd(string suffix)
            {
                if (sourceString != null && suffix != null && sourceString.EndsWith(suffix))
                {
                    // Use Substring to get the part of the string before the suffix
                    return sourceString[..^suffix.Length];
                }
                return sourceString;
            }

            // Convert unix-style path separators to Windows separators
            public string ToWindowsPathSeparatorsAsNeeded()
            {
                return sourceString.Replace('/', '\\');
            }

            // Return the index of charToFind or stringToFind occuring the nth time in a string
            // e.g. if the string is "a" and index is 3, "012a4a6a89a0" it should return 7 (i.e., the 3rd a, counting from 0)
            // e.g. if the string is "aa" and index is 3, "012aaaaaaaaa4a6a89a0" will return 7 as it counts individual successive aa's (012 aa aa aa ...)
            public int NthIndexOf(char charToFind, int index)
            {
                return sourceString.NthIndexOf(charToFind.ToString(), index);
            }

            public int NthIndexOf(string stringToFind, int index)
            {
                Match m = Regex.Match(sourceString, "((" + Regex.Escape(stringToFind) + ").*?){" + index + "}");
                return m.Success
                    ? m.Groups[2].Captures[index - 1].Index
                    : -1;
            }
        }
    }

}
