using System.Runtime.InteropServices;

namespace MSPrintAgent;

/// <summary>
/// Consulta o estado REAL da impressora no spooler do Windows (winspool.drv, sem NuGet novo).
///
/// Existe por causa de um caso real (16/08/2026, cliente 10531171000109): o agente recebeu o
/// cupom, o spooler aceitou o job, o agente respondeu OK — e NADA saiu na térmica. "Spooler
/// aceitou" nunca foi sinônimo de "papel saiu": impressora virtual (Print to PDF), impressora
/// offline ou sem papel engolem o job em silêncio. Aqui a gente pergunta ao Windows.
/// </summary>
public static class StatusImpressora
{
    // --- flags de PRINTER_INFO_2.Status (winspool) ---
    private const uint PRINTER_STATUS_PAUSED           = 0x00000001;
    private const uint PRINTER_STATUS_ERROR            = 0x00000002;
    private const uint PRINTER_STATUS_PAPER_JAM        = 0x00000008;
    private const uint PRINTER_STATUS_PAPER_OUT        = 0x00000010;
    private const uint PRINTER_STATUS_OFFLINE          = 0x00000080;
    private const uint PRINTER_STATUS_DOOR_OPEN        = 0x00400000;
    private const uint PRINTER_STATUS_NOT_AVAILABLE    = 0x00001000;
    private const uint PRINTER_STATUS_USER_INTERVENTION= 0x00100000;

    /// <summary>Dados crus do spooler para uma impressora.</summary>
    public sealed record Info(string Nome, string Porta, string Driver, uint Status, uint Jobs)
    {
        /// <summary>
        /// Impressora que NÃO é papel: Print to PDF, XPS, OneNote, Fax, "imprimir em arquivo".
        /// Reconhecida pela porta (o jeito mais confiável) e, como reforço, pelo nome do driver.
        /// </summary>
        public bool EhVirtual()
        {
            var p = Porta.ToUpperInvariant();
            if (p.Contains("PORTPROMPT") || p.Contains("SHRFAX") || p.StartsWith("NUL")
                || p.Contains("XPSPORT") || p.Contains("ONENOTE") || p.StartsWith("FILE:")) return true;

            var d = Driver.ToUpperInvariant();
            return d.Contains("PRINT TO PDF") || d.Contains("XPS DOCUMENT") || d.Contains("ONENOTE")
                || d.Contains("FAX") || d.Contains("PDFCREATOR");
        }

        /// <summary>Motivo pelo qual esta impressora NÃO vai colocar papel para fora — ou null se está apta.</summary>
        public string? MotivoBloqueio()
        {
            // Só flags inequívocas: nada de barrar impressão por status ruidoso de driver barato.
            if ((Status & PRINTER_STATUS_OFFLINE)       != 0) return "impressora offline (desligada ou sem cabo/rede)";
            if ((Status & PRINTER_STATUS_NOT_AVAILABLE) != 0) return "impressora indisponível para o Windows";
            if ((Status & PRINTER_STATUS_PAPER_OUT)     != 0) return "sem papel";
            if ((Status & PRINTER_STATUS_PAPER_JAM)     != 0) return "papel enroscado";
            if ((Status & PRINTER_STATUS_DOOR_OPEN)     != 0) return "tampa aberta";
            if ((Status & PRINTER_STATUS_USER_INTERVENTION) != 0) return "impressora pedindo intervenção do operador";
            if ((Status & PRINTER_STATUS_PAUSED)        != 0) return "fila da impressora PAUSADA no Windows";
            if ((Status & PRINTER_STATUS_ERROR)         != 0) return "impressora em estado de erro";
            return null;
        }

        /// <summary>Uma linha legível para o log e para o status.json do servidor.</summary>
        /// v1.9.3: leva também o dpi e a área que o driver informa — é o que decide se o cupom-imagem
        /// sai ponto a ponto ou reduzido, e assim dá para ver de longe (status.json) sem pedir log à loja.
        public string Resumo() => $"{Nome} [porta={Porta}; driver={Driver}; status=0x{Status:X}; jobs={Jobs}{MotorImpressao.GeometriaResumo(Nome)}]";
    }

    /// <summary>Consulta o spooler. Devolve null se não der para consultar (nunca lança).</summary>
    public static Info? Consultar(string nome)
    {
        if (string.IsNullOrWhiteSpace(nome)) return null;
        var handle = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(nome, out handle, IntPtr.Zero) || handle == IntPtr.Zero) return null;

            // 1ª chamada só para descobrir o tamanho do buffer (padrão da API do Windows)
            GetPrinter(handle, 2, IntPtr.Zero, 0, out var necessario);
            if (necessario == 0) return null;

            var buffer = Marshal.AllocHGlobal((int)necessario);
            try
            {
                if (!GetPrinter(handle, 2, buffer, necessario, out _)) return null;
                var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(buffer);
                return new Info(
                    Marshal.PtrToStringUni(pi.pPrinterName) ?? nome,
                    Marshal.PtrToStringUni(pi.pPortName)    ?? "",
                    Marshal.PtrToStringUni(pi.pDriverName)  ?? "",
                    pi.Status, pi.cJobs);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch { return null; }   // diagnóstico nunca pode derrubar a impressão
        finally { if (handle != IntPtr.Zero) try { ClosePrinter(handle); } catch { } }
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenPrinterW")]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetPrinterW")]
    private static extern bool GetPrinter(IntPtr hPrinter, uint level, IntPtr pPrinter, uint cbBuf, out uint pcbNeeded);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_INFO_2
    {
        public IntPtr pServerName;
        public IntPtr pPrinterName;
        public IntPtr pShareName;
        public IntPtr pPortName;
        public IntPtr pDriverName;
        public IntPtr pComment;
        public IntPtr pLocation;
        public IntPtr pDevMode;
        public IntPtr pSepFile;
        public IntPtr pPrintProcessor;
        public IntPtr pDatatype;
        public IntPtr pParameters;
        public IntPtr pSecurityDescriptor;
        public uint   Attributes;
        public uint   Priority;
        public uint   DefaultPriority;
        public uint   StartTime;
        public uint   UntilTime;
        public uint   Status;
        public uint   cJobs;
        public uint   AveragePPM;
    }
}
