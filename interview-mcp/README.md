# HomeSentinel Interview MCP

MCP chỉ đọc để tìm hiểu mã nguồn HomeSentinel và luyện phỏng vấn. Bộ câu hỏi: [System Design interview](../docs/system-design-interview-vi.md). Sơ đồ Understand Anything được lưu trong [knowledge graph](../.ua/knowledge-graph.json), [code lessons](../.ua/code-lessons.json) và [metadata](../.ua/meta.json). Đây là ảnh chụp tại commit ghi trong metadata; đối chiếu với mã hiện tại trước khi kết luận.

## Chạy trên Mac

Trong thư mục dự án, cần Python 3 và Git:

```bash
python3 -m venv .mcp-venv
.mcp-venv/bin/pip install -r interview-mcp/requirements.txt
.mcp-venv/bin/python interview-mcp/server.py
```

Lệnh cuối chạy MCP qua stdio, dành cho client MCP khởi chạy trực tiếp. Để chạy HTTP cục bộ thay thế:

```bash
.mcp-venv/bin/python interview-mcp/server.py streamable-http
```

Địa chỉ là `http://127.0.0.1:8765/mcp`; chỉ mở trên máy, dừng bằng Ctrl+C. Không đưa cổng này ra Internet: server không xác thực HTTP. Server không cần Docker, camera hay API key.

## Kết nối ChatGPT qua Secure MCP Tunnel

Kết nối này chưa được tạo tự động. Theo [hướng dẫn OpenAI](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels), tạo tunnel trong Platform, liên kết Platform organization và ChatGPT workspace phù hợp, cài `tunnel-client` chính thức, sau đó cấu hình client trỏ tới MCP cục bộ. Sử dụng API key có quyền tunnel cần thiết qua biến môi trường; không lưu khóa vào mã nguồn, cấu hình hoặc chat. Người tạo tunnel cần quyền Tunnels Read + Manage, người chạy cần Read + Use. ChatGPT còn cần quyền tạo custom MCP server theo [hướng dẫn kết nối](https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt). Giữ máy và tunnel-client chạy khi hỏi; tính khả dụng phụ thuộc gói và quyền workspace.

Sau khi kết nối thành công, chọn plugin trong ChatGPT và thử: “Phỏng vấn tôi về gateway outbox HomeSentinel. Hỏi từng câu, chờ tôi trả lời, phản biện và dẫn chứng đường dẫn, dòng mã.”

## Phạm vi dữ liệu

Các tool liệt kê, đọc và tìm kiếm nội dung text được Git theo dõi, đọc nội dung working tree hiện tại, có thể khác commit HEAD. Chỉ cho phép các loại file và đường dẫn được định nghĩa trong server; chặn file `.env`, khóa/chứng chỉ, symlink, dữ liệu, file nhị phân và file lớn hơn 1 MB. Không truy cập dữ liệu camera hay Git metadata. Kiểm tra trước nội dung source được commit vì không thể tự động nhận biết mọi bí mật trong mã. Kết quả đọc dài phân trang bằng `next_character_offset`. Metadata của graph thể hiện phiên bản đã phân tích, không đảm bảo graph phản ánh các thay đổi về sau.

Kiểm thử không cần camera hoặc Docker:

```bash
.mcp-venv/bin/python -m unittest discover -s tests -p 'interview_mcp_test.py'
```
