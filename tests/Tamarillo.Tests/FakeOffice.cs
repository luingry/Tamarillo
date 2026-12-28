using System;

namespace Tamarillo.Tests
{
    // Stand-ins for the parts of Word, Excel and PowerPoint the conversions use, with the parameter names their
    // object models document. Public because the engine reaches them through "dynamic".

    public enum SecuritySetting
    {
        Works,
        Throws,
        Ignored,
    }

    public sealed class FakeOffice
    {
        private int _automationSecurity = 1; // msoAutomationSecurityLow, Office's default

        public FakeOffice()
        {
            Documents = new FakeDocuments(this);
            Workbooks = new FakeDocuments(this);
            Presentations = new FakeDocuments(this);
        }

        public SecuritySetting Security { get; set; }

        public int AutomationSecurity
        {
            get => _automationSecurity;
            set
            {
                if (Security == SecuritySetting.Throws)
                {
                    throw new System.Runtime.InteropServices.COMException("policy");
                }
                _automationSecurity = Security == SecuritySetting.Ignored ? _automationSecurity : value;
            }
        }

        public int SecurityWhenOpened { get; set; }

        public object DisplayAlerts { get; set; }

        public bool ScreenUpdating { get; set; } = true;

        public bool Visible { get; set; }

        public bool HasQuit { get; private set; }

        public FakeDocuments Documents { get; }

        public FakeDocuments Workbooks { get; }

        public FakeDocuments Presentations { get; }

        public void Quit() => HasQuit = true;
    }

    public sealed class FakeDocuments
    {
        private readonly FakeOffice _app;

        public FakeDocuments(FakeOffice app) => _app = app;

        public int Count { get; set; }

        public bool ReadOnly { get; private set; }

        public string Password { get; private set; }

        public int? UpdateLinks { get; private set; }

        /// <summary>Runs while the document is being exported.</summary>
        public Action WhileOpen { get; set; }

        // Word
        public FakeDocument Open(string FileName, bool ConfirmConversions = true, bool ReadOnly = false, bool AddToRecentFiles = true, string PasswordDocument = null, bool Visible = true) =>
            Opened(ReadOnly, PasswordDocument);

        // Excel
        public FakeDocument Open(string Filename, int UpdateLinks = 3, bool ReadOnly = false, string Password = null, bool AddToMru = false)
        {
            this.UpdateLinks = UpdateLinks;
            return Opened(ReadOnly, Password);
        }

        // PowerPoint
        public FakeDocument Open(string FileName, int ReadOnly, int Untitled, int WithWindow) => Opened(ReadOnly == -1, null);

        private FakeDocument Opened(bool readOnly, string password)
        {
            _app.SecurityWhenOpened = _app.AutomationSecurity;
            ReadOnly = readOnly;
            Password = password;
            Count++;
            return new FakeDocument(this);
        }
    }

    public sealed class FakeDocument
    {
        private readonly FakeDocuments _documents;

        public FakeDocument(FakeDocuments documents) => _documents = documents;

        public void ExportAsFixedFormat(object first, object second) => _documents.WhileOpen?.Invoke();

        public void SaveAs(string FileName, int FileFormat) => _documents.WhileOpen?.Invoke();

        public void SaveAs2(string FileName, int FileFormat, int Encoding = 0) => _documents.WhileOpen?.Invoke();

        public void Close(object SaveChanges = null) => _documents.Count--;
    }
}
