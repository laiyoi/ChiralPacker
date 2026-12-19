using System.Diagnostics;
using System.Text;

namespace ChiralPacker.Core.Formats.EdgeAnim;

public sealed record SkeletonJointDef(int Index, string Name, int ParentIndex);

/// <summary>
/// Wraps edgeanimdecompiler64.exe + Edgetosmd_i.exe and injects the full `nodes` bone-name header
/// from Decima Skeleton.Joints so exported .smd clips match the .cast model skeleton 1:1.
/// </summary>
public static class EdgeAnimRunner
{
    public static bool ConvertToSmd(
        string decompilerExe,
        string edgeToSmdExe,
        string edgeSkelPath,
        string edgeAnimPath,
        IReadOnlyList<SkeletonJointDef> joints,
        string outputSmdPath,
        CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"chiralpacker_edge_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var animBase = Path.GetFileNameWithoutExtension(edgeAnimPath);
            var localAnim = Path.Combine(tempDir, Path.GetFileName(edgeAnimPath));
            var localSkel = Path.Combine(tempDir, Path.GetFileName(edgeSkelPath));
            File.Copy(edgeAnimPath, localAnim, overwrite: true);
            File.Copy(edgeSkelPath, localSkel, overwrite: true);

            // Step 1: edgeanimdecompiler64.exe -skel <edgeskel> -anim <edgeanim> -txt (writes to stdout!)
            var txtPath = Path.Combine(tempDir, animBase + ".txt");
            if (!RunExeToFile(decompilerExe, $"-skel \"{localSkel}\" -anim \"{localAnim}\" -txt", tempDir, txtPath, ct))
                return false;

            if (!File.Exists(txtPath) || new FileInfo(txtPath).Length == 0)
                return false;

            // Step 2: Edgetosmd_i.exe <txt> -> produces <animBase>.smd in CWD
            if (!RunExe(edgeToSmdExe, $"\"{txtPath}\"", tempDir, ct))
                return false;

            var generatedSmd = Directory.EnumerateFiles(tempDir, "*.smd").FirstOrDefault();
            if (generatedSmd is null) return false;

            // Step 3: Inject complete `nodes` header from Skeleton.Joints
            var rawSmd = File.ReadAllText(generatedSmd);
            var fixedSmd = InjectNodesHeader(rawSmd, joints);

            var outDir = Path.GetDirectoryName(outputSmdPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            File.WriteAllText(outputSmdPath, fixedSmd, new UTF8Encoding(false));
            return true;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static string InjectNodesHeader(string smdContent, IReadOnlyList<SkeletonJointDef> joints)
    {
        if (joints.Count == 0) return smdContent;

        var sb = new StringBuilder();
        sb.AppendLine("version 1");
        sb.AppendLine("nodes");
        foreach (var j in joints)
            sb.AppendLine($"  {j.Index} \"{j.Name}\" {j.ParentIndex}");
        sb.AppendLine("end");

        var skelIdx = smdContent.IndexOf("skeleton", StringComparison.OrdinalIgnoreCase);
        if (skelIdx >= 0)
        {
            sb.Append(smdContent.AsSpan(skelIdx));
            return sb.ToString();
        }

        var timeIdx = smdContent.IndexOf("time ", StringComparison.OrdinalIgnoreCase);
        if (timeIdx >= 0)
        {
            sb.AppendLine("skeleton");
            sb.Append(smdContent.AsSpan(timeIdx));
            return sb.ToString();
        }
        return smdContent;
    }

    private static bool RunExeToFile(string exe, string args, string workDir, string stdoutPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null) return false;
        using var fs = File.Create(stdoutPath);
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(fs, ct);
        while (!proc.WaitForExit(100))
            ct.ThrowIfCancellationRequested();
        proc.WaitForExit();
        copyTask.GetAwaiter().GetResult();
        return proc.ExitCode == 0;
    }

    private static bool RunExe(string exe, string args, string workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null) return false;
        while (!proc.WaitForExit(100))
            ct.ThrowIfCancellationRequested();
        proc.WaitForExit();
        return proc.ExitCode == 0;
    }
}
