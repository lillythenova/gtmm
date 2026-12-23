using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace gtmm.Services;

public static class ModMetadataService
{
    private sealed record DllVersionMetadata(string Version, bool IsBepInPlugin, string? PluginName);

    public static string? TryReadDllVersion(string dllPath)
    {
        return TryReadDllMetadata(dllPath)?.Version;
    }

    public static string? TryReadModVersion(string modPath)
    {
        if (string.IsNullOrWhiteSpace(modPath))
        {
            return null;
        }

        if (File.Exists(modPath))
        {
            return TryReadDllVersion(modPath);
        }

        if (!Directory.Exists(modPath))
        {
            return null;
        }

        string trimmedPath = modPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string folderName = Path.GetFileName(trimmedPath);
        if (folderName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
        {
            folderName = folderName[..^".disabled".Length];
        }

        string normalizedFolderName = NormalizeMatchKey(folderName);
        var candidates = new List<(int Rank, int Depth, string RelativePath, string Version)>();

        try
        {
            foreach (string dllPath in Directory.EnumerateFiles(trimmedPath, "*.dll", SearchOption.AllDirectories))
            {
                DllVersionMetadata? metadata = TryReadDllMetadata(dllPath);
                if (metadata == null || string.IsNullOrWhiteSpace(metadata.Version))
                {
                    continue;
                }

                string fileStem = Path.GetFileNameWithoutExtension(dllPath);
                bool matchesName = !string.IsNullOrEmpty(normalizedFolderName) &&
                                   (NormalizeMatchKey(fileStem).Equals(normalizedFolderName, StringComparison.Ordinal) ||
                                    (!string.IsNullOrWhiteSpace(metadata.PluginName) &&
                                     NormalizeMatchKey(metadata.PluginName).Equals(normalizedFolderName, StringComparison.Ordinal)));

                int rank = (metadata.IsBepInPlugin, matchesName) switch
                {
                    (true, true) => 0,
                    (true, false) => 1,
                    (false, true) => 2,
                    (false, false) => 3
                };

                string relativePath = Path.GetRelativePath(trimmedPath, dllPath);
                int depth = relativePath.Count(ch => ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar);
                candidates.Add((rank, depth, relativePath, metadata.Version));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return candidates
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Depth)
            .ThenBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Version)
            .FirstOrDefault();
    }

    private static DllVersionMetadata? TryReadDllMetadata(string dllPath)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                return null;
            }

            MetadataReader reader = peReader.GetMetadataReader();

            foreach (TypeDefinitionHandle typeHandle in reader.TypeDefinitions)
            {
                TypeDefinition typeDef = reader.GetTypeDefinition(typeHandle);
                foreach (CustomAttributeHandle attrHandle in typeDef.GetCustomAttributes())
                {
                    CustomAttribute attr = reader.GetCustomAttribute(attrHandle);
                    string? attrTypeName = GetAttributeTypeName(reader, attr.Constructor);
                    if (attrTypeName is not ("BepInPlugin" or "BepInPluginAttribute"))
                    {
                        continue;
                    }

                    if (TryReadBepInPluginArgs(reader, attr, out string? pluginName, out string? pluginVersion) &&
                        !string.IsNullOrWhiteSpace(pluginVersion))
                    {
                        return new DllVersionMetadata(pluginVersion.Trim(), IsBepInPlugin: true, PluginName: pluginName?.Trim());
                    }
                }
            }

            if (!reader.IsAssembly)
            {
                return null;
            }

            AssemblyDefinition asmDef = reader.GetAssemblyDefinition();
            string? informationalVersion = null;
            string? fileVersion = null;

            foreach (CustomAttributeHandle attrHandle in asmDef.GetCustomAttributes())
            {
                CustomAttribute attr = reader.GetCustomAttribute(attrHandle);
                string? attrTypeName = GetAttributeTypeName(reader, attr.Constructor);
                if (attrTypeName == "AssemblyInformationalVersionAttribute" &&
                    TryReadSingleStringArg(reader, attr, out string? infoValue) &&
                    !string.IsNullOrWhiteSpace(infoValue))
                {
                    informationalVersion = StripBuildMetadata(infoValue.Trim());
                }
                else if (attrTypeName == "AssemblyFileVersionAttribute" &&
                         TryReadSingleStringArg(reader, attr, out string? fileValue) &&
                         !string.IsNullOrWhiteSpace(fileValue))
                {
                    fileVersion = NormalizeFourPartVersion(fileValue.Trim());
                }
            }

            if (!string.IsNullOrWhiteSpace(informationalVersion))
            {
                return new DllVersionMetadata(informationalVersion, IsBepInPlugin: false, PluginName: null);
            }

            if (!string.IsNullOrWhiteSpace(fileVersion) && !IsZeroVersion(fileVersion))
            {
                return new DllVersionMetadata(fileVersion, IsBepInPlugin: false, PluginName: null);
            }

            Version asmVersion = asmDef.Version;
            if (asmVersion != null && !(asmVersion.Major == 0 && asmVersion.Minor == 0 && asmVersion.Build <= 0 && asmVersion.Revision <= 0))
            {
                string formatted = asmVersion.Revision > 0
                    ? $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(asmVersion.Build, 0)}.{asmVersion.Revision}"
                    : $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(asmVersion.Build, 0)}";
                return new DllVersionMetadata(formatted, IsBepInPlugin: false, PluginName: null);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? GetAttributeTypeName(MetadataReader reader, EntityHandle constructorHandle)
    {
        if (constructorHandle.Kind == HandleKind.MemberReference)
        {
            MemberReference memberRef = reader.GetMemberReference((MemberReferenceHandle)constructorHandle);
            if (memberRef.Parent.Kind == HandleKind.TypeReference)
            {
                TypeReference typeRef = reader.GetTypeReference((TypeReferenceHandle)memberRef.Parent);
                return reader.GetString(typeRef.Name);
            }

            if (memberRef.Parent.Kind == HandleKind.TypeDefinition)
            {
                TypeDefinition typeDef = reader.GetTypeDefinition((TypeDefinitionHandle)memberRef.Parent);
                return reader.GetString(typeDef.Name);
            }
        }
        else if (constructorHandle.Kind == HandleKind.MethodDefinition)
        {
            MethodDefinition methodDef = reader.GetMethodDefinition((MethodDefinitionHandle)constructorHandle);
            TypeDefinitionHandle declaringType = methodDef.GetDeclaringType();
            if (!declaringType.IsNil)
            {
                return reader.GetString(reader.GetTypeDefinition(declaringType).Name);
            }
        }

        return null;
    }

    private static bool TryReadBepInPluginArgs(
        MetadataReader reader,
        CustomAttribute attr,
        out string? pluginName,
        out string? pluginVersion)
    {
        pluginName = null;
        pluginVersion = null;

        try
        {
            BlobReader blob = reader.GetBlobReader(attr.Value);
            if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 0x0001)
            {
                return false;
            }

            _ = blob.ReadSerializedString();
            pluginName = blob.ReadSerializedString();
            pluginVersion = blob.ReadSerializedString();
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static bool TryReadSingleStringArg(MetadataReader reader, CustomAttribute attr, out string? value)
    {
        value = null;

        try
        {
            BlobReader blob = reader.GetBlobReader(attr.Value);
            if (blob.RemainingBytes < 2 || blob.ReadUInt16() != 0x0001)
            {
                return false;
            }

            value = blob.ReadSerializedString();
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static string StripBuildMetadata(string value)
    {
        int plusIndex = value.IndexOf('+');
        return plusIndex >= 0 ? value[..plusIndex].Trim() : value;
    }

    private static string NormalizeFourPartVersion(string value)
    {
        string[] parts = value.Split('.');
        if (parts.Length == 4 && Version.TryParse(value, out Version? parsed) && parsed.Revision == 0)
        {
            return $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";
        }

        return value;
    }

    private static bool IsZeroVersion(string value)
    {
        return Version.TryParse(value.TrimStart('v', 'V'), out Version? parsed) &&
               parsed.Major == 0 &&
               parsed.Minor == 0 &&
               Math.Max(parsed.Build, 0) == 0 &&
               Math.Max(parsed.Revision, 0) == 0;
    }

    private static string NormalizeMatchKey(string value)
    {
        return new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }
}
