using System.Globalization;
using System.Net;
using Microsoft.Data.Sqlite;

namespace MultiPcKvm.App.Storage
{
    // ─────────────────────────────────────────────────────────────
    //  신뢰 기기(device 테이블) 의 CRUD.
    //
    //    Create  Create(device)      새 기기 저장              → 201 / 409 / 400
    //    Read    GetAll()            저장된 기기 전부           → 목록
    //    Read    Find(id)            기기 한 대                → 있으면 기기, 없으면 null(404)
    //    Update  Update(device)      이름·IP·신뢰·확인시각 수정  → 200 / 404 / 400
    //    Delete  Delete(id)          기기 삭제                 → 200 / 404
    //
    //  그리고 위 넷을 조합한 편의 기능 하나:
    //    SavePaired(id, 이름, ip)    연결 코드를 통과한 기기를 저장한다.
    //                               처음이면 Create, 이미 있으면 Update.
    //
    //  화면 배치 (screen_layout 테이블)
    //    GetLayout(id)               저장된 배치. 없으면 null
    //    SaveLayout(layout)          배치 저장. 처음이면 201, 고쳤으면 200
    //
    //  저장된 기기 열쇠 (device 테이블의 token_out, token_in)
    //    GetTokenOut / SetTokenOut   이 기기에 연결할 때 낼 열쇠
    //    GetTokenIn  / SetTokenIn    이 기기가 나에게 연결할 때 낼 열쇠
    //
    //  프로그램 설정 (app_setting 테이블, 이름 → 값)
    //    GetSetting(이름)            없으면 null
    //    SetSetting(이름, 값)        없으면 넣고 있으면 고친다. null 이면 지운다
    //
    //  SQL 을 이 파일 밖으로 내보내지 않는다.
    //  화면(MainWindow)은 TrustedDevice 와 StoreResult 만 알고, SQL 은 모른다.
    //  나중에 저장 방식을 바꿔도 이 파일만 고치면 된다.
    //
    //  ※ 스레드: 화면 담당 스레드에서만 부른다는 전제다.
    //            LastMessage 가 공유 상태라 여러 스레드에서 동시에 쓰면 섞인다.
    // ─────────────────────────────────────────────────────────────
    public class DeviceRepository
    {
        private readonly KvmDatabase _db;

        // 마지막 작업이 왜 그렇게 끝났는지 한 줄 설명.
        // 화면 안내 문구와 시연 출력에 쓴다.
        public string LastMessage { get; private set; } = "";

        public DeviceRepository(KvmDatabase db)
        {
            _db = db;
        }


        // ═════════════════════════════════════════════════════
        //  C — Create
        // ═════════════════════════════════════════════════════

        public StoreResult Create(TrustedDevice device)
        {
            // 1) 값 검사 (400)
            //    DB 에 보내기 전에 걸러야 사용자에게 알아듣기 쉬운 이유를 줄 수 있다.
            //    DB 가 내는 오류는 "CHECK constraint failed" 같은 말이라 그대로 보여주기 어렵다.
            string? problem = Validate(device);

            if (problem != null)
                return Fail(StoreResult.Invalid, problem);

            using SqliteConnection connection = _db.Open();

            // 2) 이미 있는지 확인 (409)
            //
            // 같은 ID 로 또 만들려고 하면 PRIMARY KEY 제약 때문에 DB 가 어차피 거부한다.
            // 그래도 먼저 확인하는 이유: "이미 있다" 는 오류가 아니라 흔한 상황이라서
            // 예외로 처리하지 않고 결과값으로 돌려주고 싶다.
            if (Exists(connection, device.DeviceId))
            {
                return Fail(StoreResult.Conflict,
                    $"이미 저장된 기기입니다: {device.DeviceName}");
            }

            // 3) 넣기 (201)
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = @"
INSERT INTO device (device_id, device_name, last_ip, is_trusted, paired_at, last_seen_at)
VALUES ($id, $name, $ip, $trusted, $pairedAt, $lastSeenAt);";

            // 값은 절대 SQL 문자열에 이어 붙이지 않고 $이름 자리로 넘긴다.
            //
            // PC 이름에 ' 가 들어 있으면(예: Tom's PC) 문자열을 이어 붙인 SQL 은 깨진다.
            // 악의적인 이름이면 다른 SQL 이 실행될 수도 있다. (SQL 인젝션)
            BindAll(command, device);

            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
            {
                // Validate 가 놓친 제약 위반. (예: 앞으로 CHECK 를 추가했는데 Validate 를 안 고친 경우)
                // 마지막 방어선은 DB 다.
                return Fail(StoreResult.Invalid, "DB 제약 조건 위반: " + ex.Message);
            }

            return Done(StoreResult.Created, $"저장했습니다: {device.DeviceName}");
        }


        // ═════════════════════════════════════════════════════
        //  R — Read (목록)
        // ═════════════════════════════════════════════════════

        // 저장된 기기 전부. 최근에 연결한 순서.
        public List<TrustedDevice> GetAll()
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            // 정렬: 한 번도 연결 안 된 기기(last_seen_at 이 NULL)는 맨 뒤,
            //       나머지는 최근 것부터, 같으면 이름순.
            //
            // (last_seen_at IS NULL) 은 NULL 이면 1, 아니면 0 이 되므로
            // 오름차순으로 정렬하면 NULL 인 줄이 뒤로 간다.
            // 날짜를 ISO 8601 문자열로 저장했기 때문에 문자열 정렬이 곧 시간 정렬이다.
            command.CommandText = SelectColumns + @"
ORDER BY (last_seen_at IS NULL), last_seen_at DESC, device_name;";

            var result = new List<TrustedDevice>();

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
                result.Add(ReadRow(reader));

            Done(StoreResult.Ok, $"{result.Count}대 조회");
            return result;
        }


        // ═════════════════════════════════════════════════════
        //  R — Read (한 대)
        // ═════════════════════════════════════════════════════

        // 없으면 null. (404 에 해당)
        public TrustedDevice? Find(Guid deviceId)
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = SelectColumns + " WHERE device_id = $id;";
            command.Parameters.AddWithValue("$id", ToDb(deviceId));

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                Fail(StoreResult.NotFound, "저장되지 않은 기기입니다.");
                return null;
            }

            Done(StoreResult.Ok, "조회 성공");
            return ReadRow(reader);
        }


        // ═════════════════════════════════════════════════════
        //  U — Update
        // ═════════════════════════════════════════════════════

        // 이름·IP·신뢰 여부·마지막 확인 시각을 고친다.
        //
        // paired_at(처음 연결한 날)은 고치지 않는다.
        // 한 번 정해지면 바뀌면 안 되는 기록이라, 실수로 덮어쓰지 못하게
        // UPDATE 문에서 아예 뺐다.
        public StoreResult Update(TrustedDevice device)
        {
            string? problem = Validate(device);

            if (problem != null)
                return Fail(StoreResult.Invalid, problem);

            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = @"
UPDATE device
   SET device_name  = $name,
       last_ip      = $ip,
       is_trusted   = $trusted,
       last_seen_at = $lastSeenAt
 WHERE device_id    = $id;";

            BindAll(command, device);

            int changed;

            try
            {
                // ExecuteNonQuery 는 "몇 줄이 바뀌었는지" 를 돌려준다.
                changed = command.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
            {
                return Fail(StoreResult.Invalid, "DB 제약 조건 위반: " + ex.Message);
            }

            // 0줄이면 그런 기기가 없었다는 뜻이다.
            // SQL 의 UPDATE 는 대상이 없어도 오류를 내지 않으므로 여기서 직접 확인해야 한다.
            if (changed == 0)
                return Fail(StoreResult.NotFound, "수정할 기기가 없습니다.");

            return Done(StoreResult.Ok, $"수정했습니다: {device.DeviceName}");
        }


        // ═════════════════════════════════════════════════════
        //  D — Delete
        // ═════════════════════════════════════════════════════

        // 기기를 지운다.
        //
        // 이 기기의 화면 배치(screen_layout)와 연결 이력(connection_log)도
        // DB 가 ON DELETE CASCADE 로 함께 지운다. 여기서 따로 지울 필요가 없다.
        // (KvmDatabase.Open 에서 외래키 검사를 켜뒀기 때문에 동작한다)
        public StoreResult Delete(Guid deviceId)
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = "DELETE FROM device WHERE device_id = $id;";
            command.Parameters.AddWithValue("$id", ToDb(deviceId));

            int changed = command.ExecuteNonQuery();

            if (changed == 0)
                return Fail(StoreResult.NotFound, "삭제할 기기가 없습니다.");

            return Done(StoreResult.Ok, "삭제했습니다.");
        }


        // ═════════════════════════════════════════════════════
        //  편의 기능 — 연결 코드를 통과한 기기 저장
        // ═════════════════════════════════════════════════════

        // 처음 보는 기기면 새로 만들고(201), 이미 있으면 정보를 갱신한다(200).
        //
        // 위의 CRUD 를 조합해서 만든다. SQL 을 새로 쓰지 않는다.
        // 그래야 값 검사·오류 처리가 한 곳(Create/Update)에만 있게 된다.
        public StoreResult SavePaired(Guid deviceId, string deviceName, string? ip)
        {
            DateTime now = DateTime.UtcNow;

            TrustedDevice? existing = Find(deviceId);

            if (existing == null)
            {
                return Create(new TrustedDevice
                {
                    DeviceId = deviceId,
                    DeviceName = deviceName,
                    LastIp = ip,
                    IsTrusted = true,
                    PairedAt = now,
                    LastSeenAt = now,
                });
            }

            existing.DeviceName = deviceName;
            existing.LastIp = ip;
            existing.IsTrusted = true;
            existing.LastSeenAt = now;

            return Update(existing);
        }


        // ═════════════════════════════════════════════════════
        //  프로그램 설정 (app_setting)
        // ═════════════════════════════════════════════════════
        //
        // 이름과 값을 글자로 저장하는 단순한 표다.
        // 예) "close_to_tray" → "1",  "last_target" → "aa848e36-...."
        // 어떤 이름을 쓰는지는 화면(MainWindow) 쪽 AppSettingKeys 에 모아 두었다.

        public string? GetSetting(string key)
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = "SELECT setting_value FROM app_setting WHERE setting_key = $key;";
            command.Parameters.AddWithValue("$key", key);

            return command.ExecuteScalar() as string;
        }

        // value 가 null 이면 그 설정을 지운다. (기본값으로 돌아간다)
        public StoreResult SetSetting(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(key))
                return Fail(StoreResult.Invalid, "설정 이름이 비어 있습니다.");

            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            if (value == null)
            {
                command.CommandText = "DELETE FROM app_setting WHERE setting_key = $key;";
                command.Parameters.AddWithValue("$key", key);
                command.ExecuteNonQuery();
                return Done(StoreResult.Ok, $"설정을 지웠습니다: {key}");
            }

            // 있으면 고치고 없으면 넣는다. (setting_key 가 PRIMARY KEY 라 ON CONFLICT 로 한 번에 된다)
            command.CommandText = @"
INSERT INTO app_setting (setting_key, setting_value, updated_at)
VALUES ($key, $value, $now)
ON CONFLICT (setting_key) DO UPDATE
   SET setting_value = excluded.setting_value,
       updated_at    = excluded.updated_at;";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            command.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
            command.ExecuteNonQuery();

            return Done(StoreResult.Ok, $"설정을 저장했습니다: {key}");
        }


        // ═════════════════════════════════════════════════════
        //  저장된 기기 열쇠 (코드 없이 연결)
        // ═════════════════════════════════════════════════════
        //
        // 열쇠 = 64비트 무작위 수. 코드로 한 번 연결을 승인한 쪽이 만들어서 상대에게 준다.
        //
        //   token_out : 내가 그 기기에 연결할 때 낸다. (그 기기가 만들어 준 것)
        //   token_in  : 그 기기가 나에게 연결할 때 내야 하는 값. (내가 만들어 준 것)
        //
        // 기기를 지우면(Delete) 줄째로 지워지므로 열쇠도 같이 사라진다.
        // 그러면 다음에는 다시 코드를 입력해야 한다.

        public long? GetTokenOut(Guid deviceId) => GetToken(deviceId, "token_out");

        public long? GetTokenIn(Guid deviceId) => GetToken(deviceId, "token_in");

        // null 을 넣으면 열쇠를 지운다. (다음부터 코드 입력)
        public StoreResult SetTokenOut(Guid deviceId, long? token) => SetToken(deviceId, "token_out", token);

        public StoreResult SetTokenIn(Guid deviceId, long? token) => SetToken(deviceId, "token_in", token);

        // column 은 위 네 함수가 넘기는 고정 글자뿐이다. (사용자 입력이 SQL 에 들어가지 않는다)
        private long? GetToken(Guid deviceId, string column)
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = $"SELECT {column} FROM device WHERE device_id = $id;";
            command.Parameters.AddWithValue("$id", ToDb(deviceId));

            object? value = command.ExecuteScalar();

            // 줄이 없으면 null, 줄은 있는데 칸이 비었으면 DBNull
            if (value == null || value is DBNull)
                return null;

            return Convert.ToInt64(value);
        }

        private StoreResult SetToken(Guid deviceId, string column, long? token)
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = $"UPDATE device SET {column} = $token WHERE device_id = $id;";
            command.Parameters.AddWithValue("$id", ToDb(deviceId));
            command.Parameters.AddWithValue("$token", token.HasValue ? (object)token.Value : DBNull.Value);

            if (command.ExecuteNonQuery() == 0)
                return Fail(StoreResult.NotFound, "저장되지 않은 기기라 열쇠를 저장할 수 없습니다.");

            return Done(StoreResult.Ok, token.HasValue ? "열쇠를 저장했습니다." : "열쇠를 지웠습니다.");
        }


        // ═════════════════════════════════════════════════════
        //  화면 배치 (screen_layout)
        // ═════════════════════════════════════════════════════

        // 저장된 배치. 없으면 null. (처음 연결하는 기기 등)
        public SavedLayout? GetLayout(Guid deviceId)
        {
            using SqliteConnection connection = _db.Open();
            using SqliteCommand command = connection.CreateCommand();

            // 한 기기에 한 줄만 두지만(SaveLayout 이 고쳐 쓰므로),
            // 혹시 여러 줄이 있으면 가장 최근 것을 쓴다.
            command.CommandText = @"
SELECT position, edge_offset, screen_width, screen_height
  FROM screen_layout
 WHERE device_id = $id
 ORDER BY updated_at DESC
 LIMIT 1;";
            command.Parameters.AddWithValue("$id", ToDb(deviceId));

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
            {
                Fail(StoreResult.NotFound, "저장된 배치가 없습니다.");
                return null;
            }

            Done(StoreResult.Ok, "배치 조회 성공");

            return new SavedLayout
            {
                DeviceId = deviceId,
                Placement = new ScreenPlacement(
                    ScreenLayout.FromDb(reader.GetString(0)),
                    (int)reader.GetInt64(1)),
                ScreenWidth = (int)reader.GetInt64(2),
                ScreenHeight = (int)reader.GetInt64(3),
            };
        }

        // 배치를 저장한다. 이미 있으면 고치고(200), 없으면 새로 넣는다(201).
        //
        // 저장된 기기(device 테이블)여야 한다. 아니면 404.
        // (screen_layout 은 device 를 외래키로 가리키므로 DB 도 거부한다)
        public StoreResult SaveLayout(SavedLayout layout)
        {
            if (layout.DeviceId == Guid.Empty)
                return Fail(StoreResult.Invalid, "기기 ID 가 비어 있습니다.");

            if (layout.ScreenWidth <= 0 || layout.ScreenHeight <= 0)
                return Fail(StoreResult.Invalid,
                    $"화면 크기가 잘못됐습니다: {layout.ScreenWidth}×{layout.ScreenHeight}");

            using SqliteConnection connection = _db.Open();

            if (!Exists(connection, layout.DeviceId))
                return Fail(StoreResult.NotFound, "저장되지 않은 기기라 배치를 저장할 수 없습니다.");

            // 먼저 고쳐 보고, 고친 줄이 없으면 새로 넣는다.
            using (SqliteCommand update = connection.CreateCommand())
            {
                update.CommandText = @"
UPDATE screen_layout
   SET position      = $position,
       edge_offset   = $offset,
       screen_width  = $width,
       screen_height = $height,
       updated_at    = $now
 WHERE device_id     = $id;";
                BindLayout(update, layout);

                if (update.ExecuteNonQuery() > 0)
                    return Done(StoreResult.Ok, "배치를 고쳤습니다.");
            }

            using SqliteCommand insert = connection.CreateCommand();

            insert.CommandText = @"
INSERT INTO screen_layout (device_id, position, edge_offset, screen_width, screen_height, updated_at)
VALUES ($id, $position, $offset, $width, $height, $now);";
            BindLayout(insert, layout);

            try
            {
                insert.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteConstraint)
            {
                // 바로 위에서 기기가 있는 걸 확인했지만, 그 사이 지워졌을 수 있다.
                return Fail(StoreResult.NotFound, "DB 제약 조건 위반: " + ex.Message);
            }

            return Done(StoreResult.Created, "배치를 저장했습니다.");
        }

        private static void BindLayout(SqliteCommand command, SavedLayout layout)
        {
            command.Parameters.AddWithValue("$id", ToDb(layout.DeviceId));
            command.Parameters.AddWithValue("$position", ScreenLayout.ToDb(layout.Placement.Side));
            command.Parameters.AddWithValue("$offset", layout.Placement.Offset);
            command.Parameters.AddWithValue("$width", layout.ScreenWidth);
            command.Parameters.AddWithValue("$height", layout.ScreenHeight);
            command.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
        }


        // ═════════════════════════════════════════════════════
        //  도우미
        // ═════════════════════════════════════════════════════

        // SQLite 오류 번호 19 = 제약 조건 위반 (PRIMARY KEY, CHECK, NOT NULL, FOREIGN KEY 전부)
        private const int SqliteConstraint = 19;

        private const string SelectColumns = @"
SELECT device_id, device_name, last_ip, is_trusted, paired_at, last_seen_at
  FROM device";

        // 값 검사. 문제가 있으면 이유를, 없으면 null 을 돌려준다.
        private static string? Validate(TrustedDevice device)
        {
            if (device.DeviceId == Guid.Empty)
                return "기기 ID 가 비어 있습니다.";

            if (string.IsNullOrWhiteSpace(device.DeviceName))
                return "기기 이름이 비어 있습니다.";

            // Windows 컴퓨터 이름은 최대 15자지만, 나중에 사용자가 별명을 붙일 수 있게 여유를 둔다.
            if (device.DeviceName.Length > 100)
                return "기기 이름이 너무 깁니다. (100자 이하)";

            // IP 는 없어도 되지만, 있으면 제대로 된 주소여야 한다.
            if (!string.IsNullOrEmpty(device.LastIp) &&
                !IPAddress.TryParse(device.LastIp, out _))
            {
                return $"IP 주소 형식이 아닙니다: {device.LastIp}";
            }

            if (device.PairedAt == default)
                return "처음 연결한 시각(paired_at)이 비어 있습니다.";

            return null;
        }

        private static bool Exists(SqliteConnection connection, Guid deviceId)
        {
            using SqliteCommand command = connection.CreateCommand();

            command.CommandText = "SELECT COUNT(*) FROM device WHERE device_id = $id;";
            command.Parameters.AddWithValue("$id", ToDb(deviceId));

            return Convert.ToInt64(command.ExecuteScalar()) > 0;
        }

        // TrustedDevice → SQL 자리($이름)에 값 채우기
        private static void BindAll(SqliteCommand command, TrustedDevice device)
        {
            command.Parameters.AddWithValue("$id", ToDb(device.DeviceId));
            command.Parameters.AddWithValue("$name", device.DeviceName.Trim());

            // C# 의 null 은 DB 로 그대로 못 보낸다. DBNull.Value 로 바꿔야 NULL 이 들어간다.
            //
            // (object) 를 붙이는 이유: ? : 의 양쪽 타입이 DBNull 과 string 으로 달라서
            // 그대로 쓰면 컴파일러가 결과 타입을 못 정한다. 둘 다 object 로 맞춰준다.
            command.Parameters.AddWithValue("$ip",
                string.IsNullOrEmpty(device.LastIp) ? DBNull.Value : (object)device.LastIp);

            // SQLite 에는 참/거짓 타입이 없어서 0/1 정수로 저장한다. (CHECK 로 0, 1 만 허용)
            command.Parameters.AddWithValue("$trusted", device.IsTrusted ? 1 : 0);

            command.Parameters.AddWithValue("$pairedAt", ToDb(device.PairedAt));
            // 여기도 위의 $ip 와 같은 이유로 (object) 를 붙인다.
            command.Parameters.AddWithValue("$lastSeenAt",
                device.LastSeenAt.HasValue ? (object)ToDb(device.LastSeenAt.Value) : DBNull.Value);
        }

        // DB 한 줄 → TrustedDevice
        //
        // 번호(0, 1, 2 ...)는 SelectColumns 의 컬럼 순서와 같다.
        private static TrustedDevice ReadRow(SqliteDataReader reader)
        {
            return new TrustedDevice
            {
                DeviceId = Guid.Parse(reader.GetString(0)),
                DeviceName = reader.GetString(1),
                LastIp = reader.IsDBNull(2) ? null : reader.GetString(2),
                IsTrusted = reader.GetInt64(3) == 1,
                PairedAt = FromDb(reader.GetString(4)),
                LastSeenAt = reader.IsDBNull(5) ? null : FromDb(reader.GetString(5)),
            };
        }

        // ── 저장 형식 ─────────────────────────────────────────
        //
        // Guid     → 소문자 36자 문자열 (예: 3f2b...-....)
        // DateTime → UTC ISO 8601 (예: 2026-09-28T06:52:10.123Z)
        //
        // 형식을 고정하는 이유:
        //   SQLite 는 문자열 비교로 정렬한다. 형식이 섞이면 시간 순서가 틀어진다.
        //   컴퓨터의 날짜 표시 설정(한국식/미국식)에 따라 형식이 달라지지 않도록
        //   InvariantCulture 를 쓴다.

        private static string ToDb(Guid id) => id.ToString("D");

        private static string ToDb(DateTime time) =>
            time.ToUniversalTime().ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static DateTime FromDb(string text) =>
            DateTime.Parse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

        private StoreResult Done(StoreResult code, string message)
        {
            LastMessage = message;
            return code;
        }

        private StoreResult Fail(StoreResult code, string message)
        {
            LastMessage = message;
            return code;
        }
    }
}
