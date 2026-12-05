using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Themister_Real
{
    internal static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // บันทึกสาเหตุทุกครั้งที่โปรแกรมเจอ error ที่ไม่มีใครจับ (เดิม crash แล้วไม่เหลือหลักฐาน)
            //  - error บน UI thread: บันทึกแล้วทำงานต่อ (ไลน์ไม่หยุด)
            //  - error บน thread อื่น: Windows ปิดโปรแกรมแน่นอน — บันทึกไว้ก่อนปิด
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => CrashLog.Write("UI thread (ทำงานต่อ)", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => CrashLog.Write("background thread (โปรแกรมจะปิด)", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, e) => { CrashLog.Write("Task ที่ไม่มีใครรอผล", e.Exception); e.SetObserved(); };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Form2());
        }
    }

    /// <summary>เขียนสาเหตุ crash ลง D:\Thermistor\crash_log.txt (เขียนไม่ได้ → C:\ProgramData\ThermistorStation\logs) พร้อมจำนวน handle ตอนนั้น</summary>
    internal static class CrashLog
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

        public static void Write(string where, Exception ex)
        {
            try
            {
                var p = System.Diagnostics.Process.GetCurrentProcess();
                var text = $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {where}{Environment.NewLine}" +
                           $"handles={p.HandleCount} USER={GetGuiResources(p.Handle, 1)} GDI={GetGuiResources(p.Handle, 0)} " +
                           $"memory={p.PrivateMemorySize64 / (1024 * 1024)} MB  uptime={(DateTime.Now - p.StartTime).ToString(@"d\.hh\:mm\:ss")}{Environment.NewLine}" +
                           (ex?.ToString() ?? "(ไม่มีรายละเอียด)") + Environment.NewLine + Environment.NewLine;
                foreach (var dir in new[] { @"D:\Thermistor", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ThermistorStation", "logs") })
                {
                    try
                    {
                        System.IO.Directory.CreateDirectory(dir);
                        System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "crash_log.txt"), text, System.Text.Encoding.UTF8);
                        return;
                    }
                    catch
                    {
                        // ลองที่ถัดไป
                    }
                }
            }
            catch
            {
                // ห้าม throw ออกจากตัวบันทึก crash
            }
        }
    }
}
