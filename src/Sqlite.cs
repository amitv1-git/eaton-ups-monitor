// Minimal wrapper around winsqlite3.dll, the SQLite engine that ships with
// Windows 10/11 (System32). No NuGet package or install needed.
using System;
using System.Runtime.InteropServices;

namespace UpsMonitor
{
    internal static class SqliteNative
    {
        private const string Dll = "winsqlite3.dll";
        public const int SQLITE_OK = 0;
        public const int SQLITE_ROW = 100;
        public const int SQLITE_DONE = 101;
        public static readonly IntPtr SQLITE_TRANSIENT = new IntPtr(-1);

        [DllImport(Dll, CharSet = CharSet.Unicode)]
        public static extern int sqlite3_open16(string filename, out IntPtr db);

        [DllImport(Dll)]
        public static extern int sqlite3_close_v2(IntPtr db);

        [DllImport(Dll)]
        public static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport(Dll, CharSet = CharSet.Unicode)]
        public static extern int sqlite3_prepare16_v2(IntPtr db, string sql, int nBytes, out IntPtr stmt, IntPtr tail);

        [DllImport(Dll)]
        public static extern int sqlite3_step(IntPtr stmt);

        [DllImport(Dll)]
        public static extern int sqlite3_reset(IntPtr stmt);

        [DllImport(Dll)]
        public static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport(Dll)]
        public static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

        [DllImport(Dll)]
        public static extern int sqlite3_bind_double(IntPtr stmt, int index, double value);

        [DllImport(Dll, CharSet = CharSet.Unicode)]
        public static extern int sqlite3_bind_text16(IntPtr stmt, int index, string value, int nBytes, IntPtr destructor);

        [DllImport(Dll)]
        public static extern long sqlite3_column_int64(IntPtr stmt, int col);

        [DllImport(Dll)]
        public static extern double sqlite3_column_double(IntPtr stmt, int col);

        [DllImport(Dll)]
        public static extern int sqlite3_column_type(IntPtr stmt, int col);

        [DllImport(Dll)]
        public static extern IntPtr sqlite3_column_text16(IntPtr stmt, int col);

        [DllImport(Dll)]
        public static extern IntPtr sqlite3_errmsg16(IntPtr db);

        [DllImport(Dll)]
        public static extern int sqlite3_changes(IntPtr db);
    }

    internal sealed class SqliteDb : IDisposable
    {
        private IntPtr _db;
        private readonly object _lock = new object();

        public SqliteDb(string path)
        {
            if (SqliteNative.sqlite3_open16(path, out _db) != SqliteNative.SQLITE_OK)
            {
                string err = Error();
                SqliteNative.sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
                throw new InvalidOperationException("Cannot open database " + path + ": " + err);
            }
            SqliteNative.sqlite3_busy_timeout(_db, 3000);
        }

        public object SyncRoot { get { return _lock; } }

        private string Error()
        {
            IntPtr p = SqliteNative.sqlite3_errmsg16(_db);
            return p == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringUni(p);
        }

        public SqliteStatement Prepare(string sql)
        {
            IntPtr stmt;
            if (SqliteNative.sqlite3_prepare16_v2(_db, sql, -1, out stmt, IntPtr.Zero) != SqliteNative.SQLITE_OK)
                throw new InvalidOperationException("SQL error: " + Error() + "\n" + sql);
            return new SqliteStatement(this, stmt);
        }

        /// <summary>Runs a statement that returns no rows; returns the number of changed rows.</summary>
        public int Execute(string sql, params object[] args)
        {
            lock (_lock)
            {
                using (SqliteStatement s = Prepare(sql))
                {
                    s.BindAll(args);
                    s.StepDone();
                    return SqliteNative.sqlite3_changes(_db);
                }
            }
        }

        internal void Check(int rc, string what)
        {
            if (rc != SqliteNative.SQLITE_OK && rc != SqliteNative.SQLITE_ROW && rc != SqliteNative.SQLITE_DONE)
                throw new InvalidOperationException(what + " failed: " + Error());
        }

        public void Dispose()
        {
            if (_db != IntPtr.Zero)
            {
                SqliteNative.sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
            }
        }
    }

    internal sealed class SqliteStatement : IDisposable
    {
        private readonly SqliteDb _db;
        private IntPtr _stmt;

        internal SqliteStatement(SqliteDb db, IntPtr stmt)
        {
            _db = db;
            _stmt = stmt;
        }

        public void BindAll(object[] args)
        {
            if (args == null) return;
            for (int i = 0; i < args.Length; i++) Bind(i + 1, args[i]);
        }

        public void Bind(int index, object value)
        {
            int rc;
            if (value is double || value is float)
                rc = SqliteNative.sqlite3_bind_double(_stmt, index, Convert.ToDouble(value));
            else if (value is string)
                rc = SqliteNative.sqlite3_bind_text16(_stmt, index, (string)value, -1, SqliteNative.SQLITE_TRANSIENT);
            else if (value is bool)
                rc = SqliteNative.sqlite3_bind_int64(_stmt, index, (bool)value ? 1 : 0);
            else
                rc = SqliteNative.sqlite3_bind_int64(_stmt, index, Convert.ToInt64(value));
            _db.Check(rc, "bind");
        }

        /// <summary>Advances to the next row; false when done.</summary>
        public bool Step()
        {
            int rc = SqliteNative.sqlite3_step(_stmt);
            _db.Check(rc, "step");
            return rc == SqliteNative.SQLITE_ROW;
        }

        public void StepDone()
        {
            while (Step()) { }
        }

        public void Reset()
        {
            SqliteNative.sqlite3_reset(_stmt);
        }

        public long Int64(int col) { return SqliteNative.sqlite3_column_int64(_stmt, col); }
        public double Double(int col) { return SqliteNative.sqlite3_column_double(_stmt, col); }
        public bool IsNull(int col) { return SqliteNative.sqlite3_column_type(_stmt, col) == 5; }

        public string Text(int col)
        {
            IntPtr p = SqliteNative.sqlite3_column_text16(_stmt, col);
            return p == IntPtr.Zero ? null : Marshal.PtrToStringUni(p);
        }

        public void Dispose()
        {
            if (_stmt != IntPtr.Zero)
            {
                SqliteNative.sqlite3_finalize(_stmt);
                _stmt = IntPtr.Zero;
            }
        }
    }
}
