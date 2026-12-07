-- ============================================================
-- Data fix: Thai labels for 15 option groups whose TH rows were seeded with the English text (the short-form book pages,
-- the condo book and the pricing room-type list printed English). The wording was approved by the user (104 rows):
--   BathroomFlooringMaterials, BuildingForm, Ceiling, ConstructionMaterials, Exterior, Facilities, FloorStructure, FloorSurface, FloorType, GroundFlooringMaterials, Interior, RoomLayout, UpperFlooringMaterials, LocationView, RoomType
--
--   TH rows : the Thai label below, but ONLY where the TH description still equals the seeded English text, so a label an admin
--             already edited is never overwritten.
--
-- Codes, seq numbers, IsActive and the EN rows are untouched. Replay-safe: a second run matches nothing. One batch.
--
-- NOTE: CachedParameterRepository is an in-memory cache with a 1 hour absolute expiry; only writes made through the
-- repository evict it, so restart the API after running this script or each instance serves the old text until it expires.
-- ============================================================
SET NOCOUNT ON;

UPDATE p
SET    p.[description] = v.th
FROM   parameter.Parameters p
JOIN  (VALUES
        (N'BathroomFlooringMaterials', N'01', N'Polished concrete', N'ปูนขัดมัน'),
        (N'BathroomFlooringMaterials', N'02', N'Glazed tiles', N'กระเบื้องเคลือบ'),
        (N'BathroomFlooringMaterials', N'03', N'Marble', N'หินอ่อน'),
        (N'BathroomFlooringMaterials', N'99', N'Other', N'อื่นๆ'),
        (N'BuildingForm', N'01', N'Normal', N'ปานกลาง'),
        (N'BuildingForm', N'02', N'Good', N'ดี'),
        (N'BuildingForm', N'03', N'Very Good', N'ดีมาก'),
        (N'Ceiling', N'01', N'Smooth Gypsum', N'ยิปซัมบอร์ดฉาบเรียบ'),
        (N'Ceiling', N'02', N'T-Bar', N'ฝ้าทีบาร์'),
        (N'Ceiling', N'03', N'Wood', N'ไม้'),
        (N'Ceiling', N'05', N'Smartboard', N'สมาร์ทบอร์ด'),
        (N'Ceiling', N'99', N'Other', N'อื่นๆ'),
        (N'ConstructionMaterials', N'01', N'Normal', N'ปานกลาง'),
        (N'ConstructionMaterials', N'02', N'Good', N'ดี'),
        (N'ConstructionMaterials', N'03', N'Very Good', N'ดีมาก'),
        (N'Exterior', N'01', N'Wood', N'ไม้'),
        (N'Exterior', N'02', N'Smooth plastered brickwork and painted', N'ก่ออิฐฉาบปูนเรียบทาสี'),
        (N'Exterior', N'03', N'Shera', N'ไม้ฝาไฟเบอร์ซีเมนต์ (เฌอร่า)'),
        (N'Exterior', N'99', N'Other', N'อื่นๆ'),
        (N'Facilities', N'01', N'Passenger Elevator', N'ลิฟต์โดยสาร'),
        (N'Facilities', N'02', N'Hallway', N'ทางเดินส่วนกลาง'),
        (N'Facilities', N'03', N'Parking', N'ที่จอดรถ'),
        (N'Facilities', N'04', N'Fire Escape Stairs', N'บันไดหนีไฟ'),
        (N'Facilities', N'05', N'Fire Extinguishing System', N'ระบบดับเพลิง'),
        (N'Facilities', N'06', N'Swimming Pool', N'สระว่ายน้ำ'),
        (N'Facilities', N'07', N'Fitness Room', N'ห้องออกกำลังกาย'),
        (N'Facilities', N'08', N'Garden', N'สวน'),
        (N'Facilities', N'09', N'Outdoor Stadium', N'สนามกีฬากลางแจ้ง'),
        (N'Facilities', N'10', N'Club', N'สโมสร'),
        (N'Facilities', N'11', N'Steam Room', N'ห้องอบไอน้ำ'),
        (N'Facilities', N'12', N'Security System', N'ระบบรักษาความปลอดภัย'),
        (N'Facilities', N'13', N'Key Card System', N'ระบบคีย์การ์ด'),
        (N'Facilities', N'14', N'Legal Entity', N'นิติบุคคลอาคารชุด'),
        (N'Facilities', N'15', N'Garbage Disposal Point', N'จุดทิ้งขยะ'),
        (N'Facilities', N'16', N'Waste Disposal and System', N'ระบบกำจัดขยะ'),
        (N'Facilities', N'17', N'Kindergarten', N'สถานรับเลี้ยงเด็ก'),
        (N'Facilities', N'99', N'Others', N'อื่นๆ'),
        (N'FloorStructure', N'01', N'Reinforced Concrete', N'คอนกรีตเสริมเหล็ก'),
        (N'FloorStructure', N'02', N'Wood', N'ไม้'),
        (N'FloorStructure', N'03', N'Precast Concrete Slab', N'แผ่นพื้นคอนกรีตสำเร็จรูป'),
        (N'FloorStructure', N'99', N'Others', N'อื่นๆ'),
        (N'FloorSurface', N'01', N'Granite', N'หินแกรนิต'),
        (N'FloorSurface', N'02', N'Wood/Parquet', N'ไม้/ไม้ปาร์เก้'),
        (N'FloorSurface', N'03', N'Tiles', N'กระเบื้อง'),
        (N'FloorSurface', N'04', N'Ceramic Tiles (Glazed)', N'กระเบื้องเซรามิก (เคลือบ)'),
        (N'FloorSurface', N'05', N'Terracotta Tiles', N'กระเบื้องดินเผา'),
        (N'FloorSurface', N'06', N'rubber tiles', N'กระเบื้องยาง'),
        (N'FloorSurface', N'07', N'Polished Floors', N'พื้นขัดมัน'),
        (N'FloorSurface', N'08', N'Laminate', N'ลามิเนต'),
        (N'FloorSurface', N'09', N'Grinding Stone', N'หินขัด'),
        (N'FloorSurface', N'10', N'Marble', N'หินอ่อน'),
        (N'FloorSurface', N'99', N'Others', N'อื่นๆ'),
        (N'FloorType', N'01', N'Normal', N'ชั้นปกติ'),
        (N'FloorType', N'02', N'Mezzanine', N'ชั้นลอย'),
        (N'FloorType', N'03', N'High foundation', N'ใต้ถุนสูง'),
        (N'FloorType', N'04', N'Rooftop', N'ดาดฟ้า'),
        (N'GroundFlooringMaterials', N'01', N'Polished concrete', N'ปูนขัดมัน'),
        (N'GroundFlooringMaterials', N'02', N'Glazed tiles', N'กระเบื้องเคลือบ'),
        (N'GroundFlooringMaterials', N'03', N'Marble', N'หินอ่อน'),
        (N'GroundFlooringMaterials', N'04', N'Granite', N'หินแกรนิต'),
        (N'GroundFlooringMaterials', N'05', N'Laminate', N'ลามิเนต'),
        (N'GroundFlooringMaterials', N'06', N'Parquet', N'ไม้ปาร์เก้'),
        (N'GroundFlooringMaterials', N'07', N'Rubber Tiles', N'กระเบื้องยาง'),
        (N'GroundFlooringMaterials', N'99', N'Other', N'อื่นๆ'),
        (N'Interior', N'01', N'Wood', N'ไม้'),
        (N'Interior', N'02', N'Smooth plastered brickwork and painted', N'ก่ออิฐฉาบปูนเรียบทาสี'),
        (N'Interior', N'03', N'Wallpaper', N'วอลเปเปอร์'),
        (N'Interior', N'99', N'Other', N'อื่นๆ'),
        (N'RoomLayout', N'01', N'Studio', N'ห้องสตูดิโอ'),
        (N'RoomLayout', N'02', N'1 Bedroom', N'1 ห้องนอน'),
        (N'RoomLayout', N'03', N'2 Bedroom', N'2 ห้องนอน'),
        (N'RoomLayout', N'04', N'Duplex', N'ดูเพล็กซ์'),
        (N'RoomLayout', N'05', N'Penthouse', N'เพนต์เฮาส์'),
        (N'RoomLayout', N'99', N'Other', N'อื่นๆ'),
        (N'UpperFlooringMaterials', N'01', N'Polished concrete', N'ปูนขัดมัน'),
        (N'UpperFlooringMaterials', N'02', N'Glazed tiles', N'กระเบื้องเคลือบ'),
        (N'UpperFlooringMaterials', N'03', N'Marble', N'หินอ่อน'),
        (N'UpperFlooringMaterials', N'04', N'Granite', N'หินแกรนิต'),
        (N'UpperFlooringMaterials', N'05', N'Laminate', N'ลามิเนต'),
        (N'UpperFlooringMaterials', N'06', N'Parquet wood floor', N'พื้นไม้ปาร์เก้'),
        (N'UpperFlooringMaterials', N'07', N'Rubber tiles', N'กระเบื้องยาง'),
        (N'UpperFlooringMaterials', N'99', N'Other', N'อื่นๆ'),
        (N'LocationView', N'01', N'Pool view', N'วิวสระว่ายน้ำ'),
        (N'LocationView', N'02', N'River view', N'วิวแม่น้ำ'),
        (N'LocationView', N'03', N'Clubhouse view', N'วิวคลับเฮาส์'),
        (N'LocationView', N'04', N'Near/adjacent to elevator', N'ใกล้/ติดลิฟต์'),
        (N'LocationView', N'05', N'Near/adjacent to trach room', N'ใกล้/ติดห้องเก็บขยะ'),
        (N'LocationView', N'06', N'Corner room', N'ห้องมุม'),
        (N'LocationView', N'07', N'Garden view', N'วิวสวน'),
        (N'LocationView', N'08', N'City view', N'วิวเมือง'),
        (N'LocationView', N'09', N'Sea view', N'วิวทะเล'),
        (N'LocationView', N'10', N'Mountain view', N'วิวภูเขา'),
        (N'LocationView', N'11', N'Central floor (or central area)', N'ชั้นกลาง/โซนกลาง'),
        (N'LocationView', N'12', N'Edge room', N'ห้องริม'),
        (N'LocationView', N'13', N'Middle room', N'ห้องกลาง'),
        (N'LocationView', N'99', N'Other', N'อื่นๆ'),
        (N'RoomType', N'01', N'Standard', N'ห้องสแตนดาร์ด'),
        (N'RoomType', N'02', N'Deluxe', N'ห้องดีลักซ์'),
        (N'RoomType', N'03', N'Superior', N'ห้องซูพีเรีย'),
        (N'RoomType', N'04', N'1 bed room', N'1 ห้องนอน'),
        (N'RoomType', N'05', N'2 bed room', N'2 ห้องนอน'),
        (N'RoomType', N'06', N'Other', N'อื่นๆ'),
        (N'RoomType', N'07', N'Air-conditioned room', N'ห้องแอร์'),
        (N'RoomType', N'08', N'Fan room', N'ห้องพัดลม')
      ) v([group], code, en, th)
       ON v.[group] = p.[group]
      AND v.code = p.[code]
WHERE  p.[language] = N'TH'
  AND  p.[description] = v.en;

SELECT @@ROWCOUNT AS ParameterThaiLabelRowsUpdated;
GO
