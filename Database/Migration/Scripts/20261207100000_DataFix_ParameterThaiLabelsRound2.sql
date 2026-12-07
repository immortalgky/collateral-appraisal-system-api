-- ============================================================
-- Data fix: Thai labels, round 2 (19 rows in 3 groups). The TH rows of these option groups were seeded with English text or with
-- typos, so the screens and the book printed them as-is. The wording was approved by the user:
--   Fence, MeasurementUnits, VehicleType
--
--   TH rows : the new Thai label below, but ONLY where the TH description still equals the old seeded text, so a label an admin
--             already edited is never overwritten.
--
-- Codes, seq numbers, IsActive and the EN rows are untouched. Replay-safe: a second run matches nothing. One batch.
--
-- NOTE: CachedParameterRepository is an in-memory cache with a 1 hour absolute expiry; only writes made through the
-- repository evict it, so restart the API after running this script or each instance serves the old text until it expires.
-- ============================================================
SET NOCOUNT ON;

UPDATE p
SET    p.[description] = v.th,
       p.[UpdatedAt]   = GETDATE(),
       p.[UpdatedBy]   = N'SYSTEM'
FROM   parameter.Parameters p
JOIN  (VALUES
        (N'Fence', N'01', N'Cement Block', N'บล็อกซีเมนต์'),
        (N'Fence', N'02', N'Wood', N'ไม้'),
        (N'Fence', N'03', N'Iron', N'เหล็ก'),
        (N'Fence', N'04', N'Brick', N'อิฐ'),
        (N'Fence', N'05', N'Stainless Steel', N'สแตนเลส'),
        (N'Fence', N'06', N'No Fence', N'ไม่มีรั้ว'),
        (N'Fence', N'07', N'Wire Mesh', N'ตาข่ายลวด'),
        (N'Fence', N'08', N'Barbed Wire', N'ลวดหนาม'),
        (N'Fence', N'99', N'Other', N'อื่นๆ'),
        (N'MeasurementUnits', N'04', N'Baht/Day', N'บาท/วัน'),
        (N'MeasurementUnits', N'05', N'Baht/Month', N'บาท/เดือน'),
        (N'MeasurementUnits', N'06', N'Baht/Year', N'บาท/ปี'),
        (N'MeasurementUnits', N'PerSqm', N'Baht/Sq. Meter', N'บาท/ตร.ม.'),
        (N'MeasurementUnits', N'PerSqWa', N'Baht/Sq.Wa', N'บาท/ตร.ว.'),
        (N'MeasurementUnits', N'PerUnit', N'Baht/Unit', N'บาท/หน่วย'),
        (N'VehicleType', N'3', N'รถบันทุก', N'รถบรรทุก'),
        (N'VehicleType', N'4', N'รถ 4 wheel drive', N'รถขับเคลื่อน 4 ล้อ'),
        (N'VehicleType', N'5', N'รถ motocycle', N'รถจักรยานยนต์'),
        (N'VehicleType', N'8', N'รถตูุ๊กตุ๊ก', N'รถตุ๊กตุ๊ก')
      ) v([group], code, old, th)
       ON v.[group] = p.[group]
      AND v.code = p.[code]
WHERE  p.[language] = N'TH'
  AND  p.[description] = v.old;

SELECT @@ROWCOUNT AS ParameterThaiLabelRowsUpdated;
GO
