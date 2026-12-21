/*
	Copyright © Bryan Apellanes 2015  
*/

using System.Text.RegularExpressions;

namespace Bam.Logging
{
    /// <summary>
    /// A logger used to log events to a text file. Files are named <c>{application}_{number}.{extension}</c> in
    /// <see cref="Folder"/>; a new number is used at every start and whenever the current file reaches
    /// <see cref="MaxBytes"/>. Old files are removed only when <see cref="MaxFiles"/> or <see cref="MaxTotalBytes"/> is
    /// set (bam.logging#1); by default nothing is removed.
    /// <para>
    /// Retention assumes one writer per application name and folder: it treats every matching file as its own, so give
    /// each logger (each process or replica) its own folder or application name. A new file always takes one past the
    /// highest number in the folder, so numbers keep growing across restarts and the lowest number is the oldest file.
    /// </para>
    /// </summary>
    public class TextFileLogger: Logger
    {
        int _fileNumber;

        /// <summary>
        /// Initializes a new instance of the <see cref="TextFileLogger"/> class with a 1 MB default max file size.
        /// Logs go to Bam's profile data path unless <see cref="Folder"/> is set before the first event is written;
        /// the profile path is only read when it is the folder actually used.
        /// </summary>
        /// <param name="applicationNameProvider">Provides the application name used in log file naming.</param>
        public TextFileLogger(IApplicationNameProvider applicationNameProvider)
            : base()
        {
            ApplicationNameProvider = applicationNameProvider;
            _fileNumber = 1;
            MaxBytes = 1048576; // 1 MB
            FileExtension = "log";
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="TextFileLogger"/> class that writes to <paramref name="folder"/>,
        /// creating it if needed, without touching Bam's profile data path.
        /// </summary>
        /// <param name="applicationNameProvider">Provides the application name used in log file naming.</param>
        /// <param name="folder">The folder log files are written to.</param>
        /// <exception cref="InvalidOperationException">The folder can't be created.</exception>
        public TextFileLogger(IApplicationNameProvider applicationNameProvider, DirectoryInfo folder)
            : this(applicationNameProvider)
        {
            ArgumentNullException.ThrowIfNull(folder);
            Folder = folder;
        }

        /// <summary>
        /// Gets or sets the application name provider used for log file naming.
        /// </summary>
        protected IApplicationNameProvider ApplicationNameProvider { get; set; }

        /// <summary>
        /// Gets or sets the maximum size of any single log file created by this logger.
        /// No effect if XmlLogger, use MaxEntries instead.
        /// </summary>
        public long MaxBytes
        {
            get;
            set;
        }

        /// <summary>
        /// The most log files this logger keeps in <see cref="Folder"/>, counting the one it is writing. When a new file
        /// is started, the oldest files (by file number) are removed until the count fits. Zero or less keeps every
        /// file, which is the default. With 1, starting a file (at a roll, or the first write after a start) removes the
        /// previous one, so no earlier log survives; use 2 or more to keep history. Assumes this logger is the folder's
        /// only writer under its application name.
        /// </summary>
        public int MaxFiles
        {
            get;
            set;
        }

        /// <summary>
        /// The most bytes this logger's files may take in <see cref="Folder"/>, counting the one it is writing. When a
        /// new file is started, the oldest files (by file number) are removed until the total fits. Zero or less keeps
        /// every file, which is the default. Assumes this logger is the folder's only writer under its application name.
        /// </summary>
        public long MaxTotalBytes
        {
            get;
            set;
        }

        /// <summary>
        /// Gets or sets the file extension used for log files. Defaults to "log".
        /// </summary>
        protected string FileExtension
        {
            get;
            set;
        }

        /// <summary>
        /// Gets or sets the current file number used in log file naming for rollover.
        /// </summary>
        protected int FileNumber
        {
            get
            {
                return _fileNumber;
            }
            set
            {
                _fileNumber = value;
            }
        }

        DirectoryInfo _folder = null!;
        object _folderLock = new object();

        /// <summary>
        /// Gets or sets the directory where log files are written. Setting it creates the directory; it fails with an
        /// <see cref="InvalidOperationException"/> naming the folder when the directory can't be created. Unset, it is
        /// Bam's profile data path, read the first time it's needed.
        /// </summary>
        public DirectoryInfo Folder
        {
            get
            {
                return _folderLock.DoubleCheckLock(ref _folder, () => new DirectoryInfo(DefaultFolder()));
            }
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                try
                {
                    value.Create();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    throw new InvalidOperationException($"The log folder '{value.FullName}' can't be created: {ex.Message}", ex);
                }
                lock (fileLock)
                {
                    lock (_folderLock)
                    {
                        _folder = value;
                    }
                    this._fileNumber = 1;
                    _file = null;
                }
            }
        }

        FileInfo? _file;

        /// <summary>
        /// Gets the file currently being written to, choosing it (and applying retention) if none has been chosen yet.
        /// </summary>
        public FileInfo File
        {
            get
            {
                lock (fileLock)
                {
                    if (_file == null)
                    {
                        SetNextFileInfo();
                    }
                    return _file!;
                }
            }
        }

        /// <summary>
        /// Appends the log event text to the current log file and rolls over to a new file if the size limit is reached.
        /// </summary>
        /// <param name="logEvent">The log event to commit.</param>
        public override void CommitLogEvent(LogEvent logEvent)
        {
            string logText = GetLogText(logEvent);

            logText.SafeAppendToFile(this.File.FullName);

            SetNextFileInfoIfNecessary();
        }

        /// <summary>
        /// Formats the log event as text for writing to the log file.
        /// </summary>
        /// <param name="logEvent">The log event to format.</param>
        /// <returns>The formatted log text.</returns>
        protected virtual string GetLogText(LogEvent logEvent)
        {
            string logText = string.Format("{0}\r\n****************\r\n\r\n", logEvent.PropertiesToString());
            return logText;
        }

        object fileLock = new object();

        /// <summary>
        /// Checks whether the current log file has exceeded the maximum size and rolls over to a new file if necessary.
        /// </summary>
        protected virtual void SetNextFileInfoIfNecessary()
        {
            lock (fileLock)
            {
                if (_file == null)
                {
                    SetNextFileInfo();
                    return;
                }
                _file.Refresh();
                if (_file.Exists && _file.Length >= this.MaxBytes)
                {
                    SetNextFileInfo();
                }
            }
        }

        /// <summary>
        /// Advances to the next available log file name in the current folder, then removes the oldest of this
        /// logger's files beyond <see cref="MaxFiles"/> and <see cref="MaxTotalBytes"/>.
        /// </summary>
        protected void SetNextFileInfo()
        {
            lock (fileLock)
            {
                string appName = ApplicationNameProvider.GetApplicationName();
                // One past the highest number already in the folder, never a gap left by pruning: numbers must keep
                // growing across restarts, or a restarted run's files would be the "oldest" and pruned first.
                int highest = HighestOwnNumber(appName);
                if (_fileNumber <= highest)
                {
                    _fileNumber = highest + 1;
                }
                string fileName = string.Format("{0}_{1}.{2}", appName, _fileNumber, FileExtension);

                _file = new FileInfo(Path.Combine(Folder.FullName, fileName));

                while (_file.Exists)
                {
                    _fileNumber += 1;
                    fileName = string.Format("{0}_{1}.{2}", appName, _fileNumber, FileExtension);
                    _file = new FileInfo(Path.Combine(Folder.FullName, fileName));
                }

                Prune(appName, _file);
            }
        }

        /// <summary>
        /// Removes this logger's oldest files, by file number, until <see cref="MaxFiles"/> and
        /// <see cref="MaxTotalBytes"/> are met. Only files named <c>{application}_{number}.{extension}</c> are
        /// considered, and <paramref name="current"/> is never removed. A file that can't be removed (in use by another
        /// process) is skipped.
        /// </summary>
        void Prune(string appName, FileInfo current)
        {
            if (MaxFiles <= 0 && MaxTotalBytes <= 0)
            {
                return;
            }
            DirectoryInfo folder = Folder;
            folder.Refresh();
            if (!folder.Exists)
            {
                return;
            }

            Regex ownName = OwnName(appName);
            List<(int Number, FileInfo File)> owned = new List<(int Number, FileInfo File)>();
            foreach (FileInfo candidate in folder.GetFiles())
            {
                if (string.Equals(candidate.FullName, current.FullName, StringComparison.Ordinal))
                {
                    continue;
                }
                Match match = ownName.Match(candidate.Name);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int number))
                {
                    owned.Add((number, candidate));
                }
            }
            owned.Sort((left, right) => left.Number.CompareTo(right.Number));

            current.Refresh();
            int count = owned.Count + 1;
            long total = (current.Exists ? current.Length : 0) + owned.Sum(entry => entry.File.Length);
            foreach ((int Number, FileInfo File) oldest in owned)
            {
                bool tooMany = MaxFiles > 0 && count > MaxFiles;
                bool tooBig = MaxTotalBytes > 0 && total > MaxTotalBytes;
                if (!tooMany && !tooBig)
                {
                    break;
                }
                long length = oldest.File.Length;
                try
                {
                    oldest.File.Delete();
                    count -= 1;
                    total -= length;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine($"Couldn't remove old log file {oldest.File.Name}: {ex.Message}");
                }
            }
        }

        Regex? _ownName;
        string? _ownNameKey;

        /// <summary>The pattern of this logger's own file names, cached per application name and extension.</summary>
        Regex OwnName(string appName)
        {
            string key = appName + "\n" + FileExtension;
            if (_ownName == null || _ownNameKey != key)
            {
                _ownName = new Regex("^" + Regex.Escape(appName) + "_([0-9]{1,9})\\." + Regex.Escape(FileExtension) + "$", RegexOptions.CultureInvariant);
                _ownNameKey = key;
            }
            return _ownName;
        }

        /// <summary>The highest number among this logger's own files in <see cref="Folder"/>, or zero when there are none.</summary>
        int HighestOwnNumber(string appName)
        {
            DirectoryInfo folder = Folder;
            folder.Refresh();
            if (!folder.Exists)
            {
                return 0;
            }
            Regex ownName = OwnName(appName);
            int highest = 0;
            foreach (FileInfo candidate in folder.GetFiles())
            {
                Match match = ownName.Match(candidate.Name);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int number) && number > highest)
                {
                    highest = number;
                }
            }
            return highest;
        }

        /// <summary>
        /// The folder used when <see cref="Folder"/> was never set; read only then, the first time a file is needed.
        /// Bam's profile data path by default.
        /// </summary>
        /// <returns>The default folder path.</returns>
        protected virtual string DefaultFolder()
        {
            return GetProfileDataFolder();
        }

        /// <summary>
        /// Gets the default profile data folder path used for log file storage.
        /// </summary>
        /// <returns>The profile data folder path.</returns>
        protected static string GetProfileDataFolder()
        {
            return BamProfile.DataPath;
        }
    }
}
