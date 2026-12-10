# WallShuffle

Tool khay hệ thống nhỏ (~200 KB) đổi hình nền Windows từ Bing (12 thị trường) và Picsum, tải đúng độ phân giải màn hình, style Fill nên không vỡ.

- Click trái icon: đổi ảnh ngay. Click phải: menu (nguồn ảnh, tự đổi, chạy cùng Windows, thông tin ảnh).
- Mục `? Thông tin ảnh hiện tại`: chỉ mở trang tìm kiếm/nguồn ảnh khi bạn bấm.
- Ảnh lưu ở `Pictures\WallShuffle` (giữ 30 ảnh mới nhất).

## Build
```
dotnet publish src/frm_wallshuffle -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o out
```
Yêu cầu .NET 8 Desktop Runtime.
