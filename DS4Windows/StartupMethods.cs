/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.TaskScheduler;
using Task = Microsoft.Win32.TaskScheduler.Task;

namespace DS4WinWPF
{
    [System.Security.SuppressUnmanagedCodeSecurity]
    public static class StartupMethods
    {
        public const string LNK_NAME = "DS4Noodle.lnk";
        public const string TASK_NAME = "RunDS4Noodle";
        private const string LEGACY_LNK_NAME = "DS4Windows.lnk";
        private const string LEGACY_TASK_NAME = "RunDS4Windows";
        public static string lnkpath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), LNK_NAME);
        private static string taskBatPath = Path.Combine(DS4Windows.Global.exedirpath, "task.bat");

        public static bool HasStartProgEntry()
        {
            // Exception handling should not be needed here. Method handles most cases
            bool exists = File.Exists(lnkpath);
            return exists;
        }

        public static bool HasTaskEntry()
        {
            TaskService ts = new TaskService();
            Task tasker = ts.FindTask(TASK_NAME);
            return tasker != null;
        }

        public static void WriteStartProgEntry()
        {
            Type t = Type.GetTypeFromCLSID(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8")); // Windows Script Host Shell Object
            dynamic shell = Activator.CreateInstance(t);
            try
            {
                var lnk = shell.CreateShortcut(lnkpath);
                try
                {
                    string app = DS4Windows.Global.exelocation;
                    lnk.TargetPath = DS4Windows.Global.exelocation;
                    lnk.Arguments = "-m";
                    // Need to add the DS4Windows directory as cwd or
                    // language assemblies cannot be discovered
                    lnk.WorkingDirectory = DS4Windows.Global.exedirpath;

                    //lnk.TargetPath = Assembly.GetExecutingAssembly().Location;
                    //lnk.Arguments = "-m";
                    lnk.IconLocation = app.Replace('\\', '/');
                    lnk.Save();
                }
                finally
                {
                    Marshal.FinalReleaseComObject(lnk);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }

        public static void DeleteStartProgEntry()
        {
            if (File.Exists(lnkpath) && !new FileInfo(lnkpath).IsReadOnly)
            {
                File.Delete(lnkpath);
            }
        }

        public static void DeleteOldTaskEntry()
        {
            TaskService ts = new TaskService();
            Task tasker = ts.FindTask(TASK_NAME);
            if (tasker != null)
            {
                foreach(Microsoft.Win32.TaskScheduler.Action act in tasker.Definition.Actions)
                {
                    if (act.ActionType == TaskActionType.Execute)
                    {
                        ExecAction temp = act as ExecAction;
                        if (temp.Path != taskBatPath)
                        {
                            ts.RootFolder.DeleteTask(TASK_NAME);
                            break;
                        }
                    }
                }
            }
        }

        public static bool CanWriteStartEntry()
        {
            bool result = false;
            if (!new FileInfo(lnkpath).IsReadOnly)
            {
                result = true;
            }

            return result;
        }

        public static void WriteTaskEntry()
        {
            DeleteTaskEntry();

            // Create new version of task.bat file using current exe
            // filename. Allow dynamic file
            RefreshTaskBat();

            TaskService ts = new TaskService();
            TaskDefinition td = ts.NewTask();
            td.Triggers.Add(new LogonTrigger());
            string dir = DS4Windows.Global.exedirpath;
            td.Actions.Add(new ExecAction($@"{dir}\task.bat",
                "",
                dir));

            td.Principal.RunLevel = TaskRunLevel.Highest;
            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.DisallowStartIfOnBatteries = false;
            ts.RootFolder.RegisterTaskDefinition(TASK_NAME, td);
        }

        public static void DeleteTaskEntry()
        {
            TaskService ts = new TaskService();
            Task tasker = ts.FindTask(TASK_NAME);
            if (tasker != null)
            {
                ts.RootFolder.DeleteTask(TASK_NAME);
            }
        }

        public static bool CheckStartupExeLocation()
        {
            string lnkprogpath = ResolveShortcut(lnkpath);
            return lnkprogpath != DS4Windows.Global.exelocation;
        }

        public static void LaunchOldTask()
        {
            TaskService ts = new TaskService();
            Task tasker = ts.FindTask(TASK_NAME);
            if (tasker != null)
            {
                tasker.Run("");
            }
        }

        /// <summary>
        /// Troca as entradas antigas de inicialização ("DS4Windows.lnk" / tarefa "RunDS4Windows")
        /// pelas novas, mas só as que apontam para ESTA pasta: as de um DS4Windows original
        /// instalado em outro lugar ficam intactas.
        /// </summary>
        public static void MigrateLegacyStartupEntries()
        {
            string dir = DS4Windows.Global.exedirpath;
            try
            {
                string oldLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), LEGACY_LNK_NAME);
                if (File.Exists(oldLnk) && !File.Exists(lnkpath))
                {
                    string target = ResolveShortcut(oldLnk);
                    if (!string.IsNullOrEmpty(target) &&
                        string.Equals(Path.GetDirectoryName(target), dir, StringComparison.OrdinalIgnoreCase))
                    {
                        WriteStartProgEntry();
                        File.Delete(oldLnk);
                    }
                }
            }
            catch { /* conveniência: em caso de erro, o usuário reativa nas configurações */ }

            try
            {
                TaskService ts = new TaskService();
                Task old = ts.FindTask(LEGACY_TASK_NAME);
                if (old != null && ts.FindTask(TASK_NAME) == null)
                {
                    bool ours = false;
                    foreach (Microsoft.Win32.TaskScheduler.Action act in old.Definition.Actions)
                    {
                        if (act is ExecAction exec &&
                            string.Equals(exec.Path, taskBatPath, StringComparison.OrdinalIgnoreCase))
                        {
                            ours = true;
                        }
                    }
                    if (ours)
                    {
                        WriteTaskEntry();                           // cria a nova (precisa de admin)
                        ts.RootFolder.DeleteTask(LEGACY_TASK_NAME); // só remove se a nova foi criada
                    }
                }
            }
            catch { /* sem admin: a tarefa antiga continua funcionando */ }
        }

        private static string ResolveShortcut(string filePath)
        {
            Type t = Type.GetTypeFromCLSID(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8")); // Windows Script Host Shell Object
            dynamic shell = Activator.CreateInstance(t);
            string result;

            try
            {
                var shortcut = shell.CreateShortcut(filePath);
                result = shortcut.TargetPath;
                Marshal.FinalReleaseComObject(shortcut);
            }
            catch (COMException)
            {
                // A COMException is thrown if the file is not a valid shortcut (.lnk) file 
                result = null;
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }

            return result;
        }

        private static void RefreshTaskBat()
        {
            string dir = DS4Windows.Global.exedirpath;
            string path = $@"{dir}\task.bat";
            FileStream fileStream = new FileStream(path, FileMode.Create, FileAccess.Write);
            using (StreamWriter w = new StreamWriter(fileStream))
            {
                string temp = string.Empty;
                w.WriteLine("@echo off"); // Turn off echo
                w.WriteLine("SET mypath=\"%~dp0\"");
                temp = $"cmd.exe /c start \"RunDS4Noodle\" %mypath%\\{DS4Windows.Global.exeFileName} -m";
                w.WriteLine(temp);
                w.WriteLine("exit");
            }
        }
    }
}
