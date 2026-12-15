# QuickTranslate

Phần mềm dịch nhanh chạy nền trên Windows. Bôi đen chữ ở bất kỳ đâu là dịch được ngay tại chỗ, không cần mở trình duyệt hay copy dán qua lại.

Viết bằng C# (.NET Framework 4.x), build thẳng bằng `csc.exe` có sẵn trong Windows — **không cần cài Visual Studio**.

## Tính năng

- **Bôi đen là dịch.** Chọn chữ ở bất kỳ ứng dụng nào, một nút nhỏ hiện ra cạnh đó, bấm vào là dịch. Có thể bật chế độ dịch luôn không cần bấm.
- **Phím tắt `Ctrl+Alt+T`** dịch đoạn đang chọn, dùng cho app không nhận bôi đen chuột.
- **OCR `Ctrl+Alt+O`** — kéo chọn một vùng màn hình (ảnh, video, PDF scan, phần mềm không bôi đen được...), app nhận dạng chữ trong vùng đó rồi dịch. Hỗ trợ hai cách nhận dạng: AI nhìn ảnh (Gemini, GPT-4o, Claude) hoặc Windows OCR offline.
- **Nhiều dịch vụ dịch:** Google (miễn phí, không cần key), DeepL, và AI theo chuẩn OpenAI (Gemini, Groq, OpenRouter, Ollama chạy local, OpenAI...), Claude (Anthropic). Có tab "Tất cả" để so sánh song song.
- **Tự đổi chiều dịch** giữa hai ngôn ngữ chính/phụ tùy theo chữ bôi đen là ngôn ngữ nào; đổi ngôn ngữ đích ngay trong popup.
- **Nút nghe phát âm** — tải và phát giọng đọc bản dịch, tự giải mã MP3 bằng thư viện C# thuần (không phụ thuộc codec của Windows).
- Giao diện popup bo góc, có bóng đổ, tự theo **dark mode** và màu accent của Windows, kéo di chuyển được, co giãn đúng theo **tỉ lệ phóng màn hình (125%, 150%...)**.
- Cài đặt lưu tại `%AppData%\QuickTranslate`, API key được mã hoá bằng DPAPI theo tài khoản Windows đang đăng nhập.

## Build

Cần máy Windows đã có .NET Framework 4.x (có sẵn trên hầu hết Windows 10/11).

```
build.bat
```

Sinh ra `QuickTranslate.exe` — một file duy nhất, không cần cài thêm gì khác.

## Cấu hình

Mở bằng icon khay hệ thống → **Cài đặt**, điền vào phần dịch vụ muốn dùng:

| Dịch vụ | Cần gì |
|---|---|
| Google | Không cần gì, dùng được luôn |
| DeepL | API key tại deepl.com |
| AI (kiểu OpenAI) | Base URL + API key + tên model. Ví dụ Gemini: `https://generativelanguage.googleapis.com/v1beta/openai` |
| Claude | API key tại platform.claude.com |

## Giấy phép

Mã nguồn của dự án: phát hành tự do, dùng thoải mái.

Dự án nhúng kèm [NLayer](https://github.com/naudio/NLayer) (giấy phép MIT) để giải mã MP3 cho tính năng nghe phát âm.

## Lưu ý

- Google/DeepL/dịch vụ AI nhận được **nội dung mày bôi đen hoặc ảnh chụp màn hình** để dịch — đừng dùng cho tài liệu mật nếu không tự host (Ollama local không gửi dữ liệu ra ngoài).
- Dịch Google không cần key là endpoint không chính thức, có thể bị giới hạn (lỗi 429) nếu dùng nhiều từ một mạng chung.
