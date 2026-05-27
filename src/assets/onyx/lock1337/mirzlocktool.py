import customtkinter as ctk
import tkinter as tk
from tkinter import filedialog, messagebox
import os
import shutil
import subprocess
import random
import webbrowser
import logging
import sys
import base64
from PIL import Image
from io import BytesIO
import tempfile
from threading import Thread
import time

# Ссылки на соцсети
TELEGRAM_URL = "https://t.me/mirzcor"
DISCORD_URL = "https://discord.gg/dfNczbDwPD"
HELP_URL = "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.15/dotnet-runtime-8.0.15-win-x64.exe"  # Ссылка на помощь

class RPFLocker:
    def __init__(self):
        self.processes = []
        self.is_processing = False
        self.loading_progress = None
        
        self.window = ctk.CTk()
        self.window.title("MirzLockTool")
        self.window.resizable(False, False)
        ctk.set_appearance_mode("dark")
        
        # Base64 код иконки
        icon_base64 = "iVBORw0KGgoAAAANSUhEUgAAAQAAAAEACAYAAABccqhmAAAACXBIWXMAAAsTAAALEwEAmpwYAAAYNElEQVR4nO2dfW8U1RfHz+xThWKh6JswvgTjX0YlYELiP6YEY0GggEYNVF/AL5YiLVCgz03EF6F/GyUQfC9SHvq4uzN7fn/Uc3v2drbd3e7O7M75fpIbqmyHuTv3fO855557J2BmAgDYJJf2DQAA0gMCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAGAYCAIBhIAAAWIaZTbTV1VWenp4mIqIgCKhQKFAQBBQEQcpPAKRFLpdzY0B+JiKampqiV69ecdpjNomW+g0kKQDMzL/88gsRERUKBSoWi2mOP5AyuVyOcrkcFYtFyuV2nOGJiQliZn758iUEIEvt33//ZWFyctKpvlZ+eAN2kOcvxh8EAd26dYvCMGQIQAbbixcvmJm5Wq06ERBECLQYgGyixb5QKFA+nyei3Zlfxsd/E0bq4xYC0GEBqFQqHEURM++GA0EQUD6fhwBkHP1sRfCJiCYnJ4mZOQxDrlQqzMz8X8iY+riFAHRYAMIw5CiKuFar1YlAPp+nUqmUysAE3UdEXpof80dR5MYGMzOSgBlrkgSUGC8MQycCt2/fjs0JgOzgx/y5XI4mJiZIjF43ZubXr19DALLUxAMQo2feUf1qtcq1Wo1v377tBko+n9+zNAT6myAIqFQquZj/1q1bxLwzEVSrVTcOIAAZbXECUKvVuFqtOq/gzp07bsDoNWLQn/gxvxj/5OQkibHL869Wq/AAstziBIB5N/aT/y8iIO4iBKA/EYPP5XJUKBRczK9nfnnukhOCB5Dh1sgDkAceJwI6WQT6C72yIwVfExMTJM9bXH5t+BCADLdGHoBGDwTJCRCRcx0PkxOQcELnFvR/W0bXYXTquxDD991+7e7HAQHIaGtWAHROQJYIZUC1a6xxlYb6etbDjG7kWnTML26/xPzVatWt9/tAADLamhEA+XtxD5k7kxPQA3xwcJDee+89IrIbYmjvR38377//Ph09erTta8r3qUVVG7+uAWk0DiAAGW3NCkBcnYCIgC4dbRUx9KGhIfr999/56tWr7pqWREB7PTo+Hxsboz/++IPfffdd97lWkGSfNKLdmF+LujxTCAAEIBY9QHTFoM4JiME2G7Pq0OGtt96iZ8+ecblc5osXL+65joWlR52hJyL64osvaGtri//55x8WD6CZ78APqUqlUl15rxi+fo4HAQHIaGtWAHx0kYifE2hWAPTnjh49Sn/++Scz75SbahHwXeIsIq66zNLnz593z+bJkyf89ttvExG17BVpT2piYsIl/MIw5HK57Db5HAQEIKOtXQHwcwJaBORQkWYGvQzOI0eO0N9//+2u/fLlSx4dHSUiyuSGpP1WPUZGRtxzYWZ++vQpDw4Out/bDx3rN9rYI7O/rvE/CAhARlu7AqDXh/2cgGwpbdYIiOoFoFwuc61W47W1tdhwIAv4hi85lC+//JL+23PP5XKZmVsTANnU02jm16K9X9Iv7nkzQwAy1w4jAPJ7cSLQ7KEiOgfw119/MfNueMG8M+BEBLQnkIWQwDf+8+fP038GVrc9+9mzZw0FQH8PcRt7JicnSc/6usinnecNAchYa1cAfHQRiZ8Y3G83YZwHINcSEXjz5g1//fXXRLRXBPqZRjF/uVx2LjrzwR6AFoD9tvTKddsBApDR1ikB0JllZuapqam6QdnIYLUHoAVAZintCVy4cMEZTr9VCsbN1DLznzt3zm3LrlQqru8HCYBfMKXDpNu3bxNzfcy/X6XfQUAAMto6JQDMjTcQ7XeoiBaAJ0+eMPNuzYEft7569cqJgD6wsh/w1/m12+8fyybfnxidFgC/z7q015/59caedtx+/9kyQwAy1zolADoP4NcJ7HeoSJwHoAVAREWM4+XLl/zVV18RETWVaOwl5HvQbr+e+fVz0BtwDvIARAD0AZ6yhfewhq+fLzMEIHOtkx6AptlDReIEwE8w6qo15p2cgHgCWlh6OScgKyNi/HqpT1Y94r5D5r0egE6C6o09ku3Xtf2dfJ7MEIDMtW4JQLOHiuwnAHKdOE/g9evXrk6gFzcQNRvzS2IuLjY/yAPQMf+dO3eIeXcFJYoil0/oBBCAjLZuCQDzwYeKyM9EjQXAvzedE1hdXe3ZnIBfkKONX97FIOK43/fHXC8AEuvrmN/f2OMvzXYCCEBGWzc9gLhDRaRi0C8Z1suAcR6AIIkt8QRevXrlcgK99EYj7eHomF+KfPS220ZxetwqgCwdigDojT3+yc4QAAhAagLg0+hQkWY8AP8aesAz7+QE/IrBtIuF/BdsjIyM7En4HUScAGhPxz/AUwttp4EAZLQlKQBxh4qIkTbyAOKuE5cT0EuEaScG49x+mfm3t7frxGs//BBAkqhEu+v8EutXq9WGycROAAHIaEtKAOTf0JnpO3fuuNlscHCwKQGQ6+glR7nmixcvnCeQ9HkCvtehZ34d87finku/nj59ykNDQ+7f0sYvoqo9o24AAchoS1IA4g4VkYrBI0eOuEKgZjwAQTwBcat1TqBUKiXmATQb87dSlKNDANkOfOvWrZYP8+gEEICMtqQ9APlTz1aTk5N05MgRdx5AM+6xIElBXTuvNxD5M3O3BEFcfj3zxyX8WkE8gCdPnvDAwEDDCr8ksCYA/VVi1ifodfEgCCgMQ8rlcjQ+Ps7Hjh0LBgYG3N8zc1PGKm6+fD4MQxoaGqJ79+4xMwePHz+u+0w3+0VEFEURnT9/nh49esTHjx+nSqVChUKBarVa2yFJPp+nqakpunbtGtdqNarVakS0059+q4bsG9JWoKRakh6Aj47fa7Wa2//e6sym3Wp9zW4dKhJ3mEdczO/vvW8VmeUlcagTqY2Kh7oFPADQccSQarUaMTOVSiU3S7dqqP7nxRN48OABE1Hw22+/UalUomq1euj7lnuUfzcIAjfzP3z4kIeHhykMQyoUCm5AtSs8zEwDAwPuOu0evgpaAwKQELlcjpjZ/dkO2rjE2CSMGBoaopmZGQ6CIHj8+DHl83knOPK77fy7egtuGIZ07tw5mp2d5ePHj1O1WqVisejupd1+ibHre20lPALtAwFIAP+0oE6559pIwjCk48eP08zMDBORywkcxjAPMv58Pl9npIftV9wpQKC79E5ROWgJ3+jESIeGhuj+/fs8OjpKtVqtpRUBf2OPTmKOjIzQo0ePeHh4mCqVCl6cmhEgAH2OfwZBGIZ07NgxmpmZ4QsXLlAURU2fXizX001i/tnZWT558iSFYXioHAboLRAC9DF+TkDH4sePH6e7d++6cECW6PZDG7V4FLLUd+LEiY7F/KB3gABkCP3GojAMaXh4eE9OgGjX0OMMWBJyEvM/ePDAGb+sxXcylwHSBSFARtBuu04MyuqAzgno39HICoVO+J08eZLK5bKb+UG2gAeQIcT4ZaaPoojCMKS3336b7t27x7lcLvj111+pWCxSFEXud/TvR1FE586dc+v8URS59fleOogEdAYzT9SCuxo3Q4tRDw8P0/T0NI+OjtYt4fmfO3/+PM3Pz/M777yz53PwALKHGQ9A15VnVQziCoWIdlx7EYGHDx86T0BWD5iZoiiikZERevjwoVvn92P+rCOJVCI6MGGaFcx5AOImZ30283MCRFQXDly4cMENcnH75+fneXh4mMrlsivvtYR/EKkFbPSSiMrlMhERVatVCoKgrkw2q2gPQDYJScXg3bt3+eLFi26pb3Z2lk+cOEFRFLmXm1iZ+QU9JmS8ZB0zAvDzzz8HGxsblM/nKQxDE+vYjXIC1WqVhoeH6fbt27y0tETT09NuY4/lTTi1Wo0KhQJtbm7S//73PxPqF2TdCIQgCOjKlSt0//59PnLkiKuQI6K6wpYsz3qS+dcbksTV9ffxZ/278Me9rHKUy2UaHx8PZmdnMz9BEBnyAAqFAi0vL9P4+HiwtbVFQRBQpVJJ+7YSRSf9iMit+UdRtCcvkmXjJ6rfHRlF0R7jt3IAiY1e0u4Mt7CwQMwcTE9P8+DgoNvPLoMgy/hejr9qYAkRPNnboI3fXyLNMuYEoFAo0OLiIuXz+WBqaoqLxaKLfWu1mokYOG52z/qM7yOJYN/4D3NeQz+S7SkvBnnoc3Nz9MMPPwTlctklBn33OIsDwZqhC/oYLKIdt79YLFK5XKYbN24445fPWsGUAEiiR2b85eVl+umnn4KtrS3K5/NuiZDIrqFYQJ7/9vY23bx5M5ifn99zKpEVETAlAET1M0E+n6f5+XkaHx8PNjc3ScIBIjJRJ2AJcfkl5yNu/9zcnHuVu8XnbSYHQESu5FV+lpzAwsICEVFw//59LhQKdTkBkA3k2ZdKJdre3q4zfj88sIQ5D8AvCZacwMLCAn3//fcuHKhUKplfFcgyvjHrhN/Nmzf3GL9VzI3wuBiPmalYLNLS0hL9+OOPwfb2Ng0MDLhwIO73QW+jn3MURbExvzZ+q8/VVCVgHHrNV7bEXrlyhe7evctHjx51uYJOnYHnH6dloQIxDcS7Y955q1ClUqEbN24Ec3NzbqNTFEX71kJYsA1TOYA4ZJDIQJCKQWYOZmdnWV6yoesFWjVWPZDkVB498+g38FhE52Y69V00ivnlBS36c5YxFwL4aEPUb+5ZWVmh7777LlhfX3czSKdyAvo6Vo1eIwbZyfJbv8hHYn7BuuEL5gXARy8RLi0t0c2bN4Pt7W0qFouxM0ezA0lm+q2tLXr+/HldKNCOV9HP+PG5COLz589pc3Ozre9CH/giG72kyEdmfsvZ/oboLyXLrVn0GfsyY4yNjdH6+jqHYVj3ks9mkZddMjO/efOGz549S5OTk8S8+wps//NZRr/gVF7Gee/ePTp9+jStrq66z7R6Tf3q9HK5zN988w0RERWLxbZen849MG673VK/gcQ62iT+m3HELb106RJtbm66wcW8+1bbg5DBycy8ubnJp0+fJiKihw8fkv57GcDNXrcf8d/+y8y8tLREREQfffQRra+vu8+1QhRF7rlsb2/ztWvXnKDLYSitwj0wbrvdUr+BxDraogAI+XyeisUiERFdv36d1tfX3au5m311tRaAjY0NPnv2rBucMzMzxMzOu8i6ADDvvE5cPKKFhQV3AtGpU6dobW2NmVsXALne1taWm/nF8NvN3XAPjNtut9RvILGOtkkul6NSqeQG6aVLl2hjY8OJgE/cwPUF4LPPPnPX1iIghpEl45cZX37WYdTKygrl83kXap0+fZpev37tPtvKNZl3jP/69et1xt/KuxEhABluhxEAfya5evWq8wQqlYobiPpPHx0CnDlzhoiIBgYG3PW1CPg5gf2u2w+IwWrPZnFx0RmoeFinTp2iN2/euN/ZjyiK6nIr29vbzvjbjfkhABlu7eIPIpmtLl265NxVEQEZlHHECYCe/XK5HD169IiYdz0GMZp+DgmkLxIyMTMvLy+7twtrYf3000+dAOwXWsn3omN+MX7Z39GJJVvugXHb7Zb6DSTW0TY5KCewubnp3FqdhfbRIYAkAWWWkkGbz+ddYjBLOQHt9i8tLVGpVHJ9lv4T7QhAszmAbsT8PtwD47bbLfUbSKyjHUJcVp0T8MMBH38VQDwA7abqmFU8AX/m7Bd0jO7H/DI7a/HTAhC3CiDX09dk7nzM78M9MG673VK/gcQ62iFkadDPCWxsbHCtVnNuqc4J6NUCXwD0NfV1/zuVts6ANL3sEeiYX5ifn3czvoQ+0tdmBYA5fuaX7+0w8X4c3APjttst9RtIrKMdQg8ySeAREV2+fNnFr7pYSBe9MMcLgPzsz4ziCYRh6HICIia9KgBx97iysuLCJql61IbfjACEYeg8LB3z5/N5Jyz6+XQC7oFx2+2W+g0k1tEukcvl3OC+evUqlcvlullbjPcgAfCvKdeVnICEAzrf0KtoY11cXHQxf6OCnGYEIM74fQ+i03APjNtut9RvILGOdhD/ldqFQsHlBC5fvkxra2uuMs33ADY2NmJDAN99jcsJSEJQkoK96AXo+ojFxUWX7dczv3/uYlwSUAtcUjG/D/fAuO12S/0GEutoF5EMvgzksbGxurLhZkIAH72cpXMCuoquF9Bhjl6tWFhYcMav+3GQB6AFQOcRNjc3+dtvv3Xfdzdifh/ugXHb7Zb6DSTW0S6hZzWdE7hy5Qq9efNmTyZ/fX29bhmwETpRJtd+8OABMe+GFcx7M+RJ0yjm1wk/HfM3KwBa6PwiH/3acggABCBVAfDRlW2XL18mWRWQP9fX15vyAPxXVct19RKhhANp5gSkGi9unV8L2H7I9/DJJ584AWhU5NPNmN+He2DcdrulfgOJdbSL+DmBfD7vcgJjY2O0trbmDMUvBNrvmrpIJi4n4BcKpeEF6Jhfb+xpVJTji4FfCCQ1FcyNi3ySOjuhmXHV7y31G0isowki1YI6HJDs9uvXr2OTgAfhx9J+xWBSxu/H/HHlvQfF/D7aA5DNQJubm3uMv9suv0+nxl4vt9RvILGOJkjcoSKXL1+mjY0NXl9f51OnTrnPtXJNKRaS60pOQIcA2kC7IQp6VUOuv7S05IzUL/BpRQA+/vhjWl9f52q16tz+UqnkvkMIAASgLwTAL0rRFYOrq6v8+eefExG17M76y2aFQsGtDkhOoNuHiuh6BOadmX9gYKAu4deqkUp/zpw5Q6urq27mTzrm90l7zCbRUr+BxDqaIP7g18VCo6Oj9OGHH7r/3yx6NYCofpVAwgFJxunKwU6ji5xkqY+ofmmule9G+kJE9MEHH9Do6Kjrb9Ixv0/aYzaJlvoNJNbRFNGbfYhaM/y4a8mfejedXzHYqVWBRjG/HObh7+prx1j1bkj5724X+TRD2mM2iZb6DSTW0RTRRT2dOgFYrimHX+i9A42KhdrxCOJi/sXFxYYxfzt903UCcUU+8AAgAH0tAN0axNqjECPSOYHDHjQad5jHyspK3VJfJ4xUC0CaM75P2mM2EbtI+wYS62jG8GdImY07faiIXmZcWlras9TXSwbbadIes4nYRdo3kFhHM4a/IkBUv9W2nUNF/CVEXeSzvLxc5/YfJubvF9Ies4nYRdo3kFhHM47MyjonMDc3R8zN5wT8hJ8g2f5Oxfz9QtpjNhG7SPsGEuuoAXzD9I8XO+hQEf12Hb2xx4/5eyFDnwRpj9lE7CLtG0isowbQS4QHHSqil/Q0jQ7wbPftOv1M2mM2EbtI+wYS62jGiVs204m6/Q4Vkdm+mcM8/H8zy6Q9ZiEAEIBDcdChIgcd5kFELW/syRJpj1kIAATgUPhbaBsdKnKYwzyyTNpjFgIAATgUcYeKlEql2DoB5voDPC2s8x9E2mMWAgABOBT+bsS4nIDM/HNzc+6orWZj/qyLQ9pjFgIAAegofk5APIHFxUVn/DpcsOby+6Q9ZpNoAYwDALvYlngAjAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAwEAAADAMBAMAw/wdfNeHcICuFLwAAAABJRU5ErkJggg=="  # Сюда вставить base64 код иконки
        
        try:
            icon_data = base64.b64decode(icon_base64)
            icon_image = Image.open(BytesIO(icon_data))
            with tempfile.NamedTemporaryFile(suffix='.ico', delete=False) as icon_file:
                icon_image.save(icon_file.name, format='ICO')
                self.window.iconbitmap(icon_file.name)
                self.window.after(1000, lambda: os.remove(icon_file.name))
        except Exception as e:
            logging.error(f"Ошибка при установке иконки: {str(e)}")
        
        self.window.protocol("WM_DELETE_WINDOW", self.on_closing)
        self.show_main_screen()

    def on_closing(self):
        try:
            if self.loading_progress:
                self.loading_progress.stop()
                self.loading_progress.place_forget()
                self.loading_progress = None
            
            for process in self.processes:
                try:
                    process.kill()
                except:
                    pass
            self.processes.clear()
            
            self.window.quit()
            self.window.destroy()
            
        except Exception as e:
            logging.error(f"Error during closing: {str(e)}")
        finally:
            sys.exit(0)

    def center_window(self, width, height):
        screen_width = self.window.winfo_screenwidth()
        screen_height = self.window.winfo_screenheight()
        x = (screen_width - width) // 2
        y = (screen_height - height) // 2
        self.window.geometry(f"{width}x{height}+{x}+{y}")

    def show_main_screen(self):
        self.center_window(250, 170)

        for widget in self.window.winfo_children():
            widget.destroy()

        frame = ctk.CTkFrame(self.window, fg_color="#0f0f0f")
        frame.place(relx=0, rely=0, relwidth=1, relheight=1)

        # Добавляем кликабельный текст-подсказку над заголовком
        help_text = ctk.CTkLabel(
            frame,
            text="Не лочится архив?",
            font=("Segoe UI", 9),
            text_color="#666666",
            cursor="hand2"
        )
        help_text.pack(pady=(10, 0))
        help_text.bind("<Button-1>", lambda e: webbrowser.open(HELP_URL))

        title = ctk.CTkLabel(
            frame,
            text="mirz lock tool",
            font=("Bahnschrift Light", 20),
            text_color="#cccccc"
        )
        title.pack(pady=(5, 10))

        select_button = ctk.CTkButton(
            frame,
            text="Select RPF file",
            command=self.process_rpf,
            height=30,
            fg_color="#0f0f0f",
            hover_color="#171717",
            corner_radius=6,
            font=("Segoe UI", 11)
        )
        select_button.pack(pady=(0, 10), padx=20)

        social_frame = ctk.CTkFrame(frame, fg_color="transparent")
        social_frame.pack(fill="x", padx=20)

        # Кнопки в одну линию
        button_width = 110  # Увеличенная ширина для двух кнопок

        telegram_button = ctk.CTkButton(
            social_frame,
            text="Telegram",
            command=lambda: webbrowser.open(TELEGRAM_URL),
            width=button_width,
            height=30,
            fg_color="#0f0f0f",
            hover_color="#171717",
            corner_radius=6,
            font=("Segoe UI", 11)
        )
        telegram_button.pack(side="left", padx=2)

        discord_button = ctk.CTkButton(
            social_frame,
            text="Discord",
            command=lambda: webbrowser.open(DISCORD_URL),
            width=button_width,
            height=30,
            fg_color="#0f0f0f",
            hover_color="#171717",
            corner_radius=6,
            font=("Segoe UI", 11)
        )
        discord_button.pack(side="right", padx=2)

    def get_resource_path(self, relative_path):
        try:
            base_path = getattr(sys, '_MEIPASS', os.path.abspath("."))
            return os.path.join(base_path, relative_path)
        except Exception as e:
            logging.error(f"Ошибка при получении пути к ресурсу: {str(e)}")
            return os.path.join(os.path.abspath("."), relative_path)

    def copy_required_files(self, temp_dir):
        try:
            required_files = [
                'RageLib.dll',
                'RageLib.GTA5_open.dll',
                'RageLib.GTA5_mirz.dll',
                'gtav_aes_key.dat',
                'gtav_hash_lut.dat',
                'gtav_ng_key.dat',
                'gtav_ng_decrypt_tables.dat',
                'gtav_ng_encrypt_tables.dat',
                'gtav_ng_encrypt_luts.dat',
                'open.exe',
                'mirz.exe',
                'rpf.exe',
                'rpf.dll',
                'rpf.runtimeconfig.json',
                'rpf.deps.json'
            ]

            for file in required_files:
                try:
                    src = self.get_resource_path(file)
                    dst = os.path.join(temp_dir, file)
                    shutil.copy2(src, dst)

                    if file == 'RageLib.GTA5_open.dll':
                        gta5_dll = os.path.join(temp_dir, 'RageLib.GTA5.dll')
                        shutil.copy2(dst, gta5_dll)

                    if file.endswith('.exe') and os.name == 'posix':
                        os.chmod(dst, 0o755)

                except Exception as e:
                    logging.error(f"Ошибка при копировании {file}: {str(e)}")
                    raise

            return True

        except Exception as e:
            logging.error(f"Ошибка при копировании файлов: {str(e)}")
            return False

    def show_progress(self, text="Processing file"):
        notification = ctk.CTkToplevel(self.window)
        notification.attributes('-topmost', True)
        notification.overrideredirect(True)
        notification.configure(fg_color="#0f0f0f")
        
        container = ctk.CTkFrame(
            notification,
            fg_color="#0f0f0f",
            width=len(text) * 6 + 80,
            height=20
        )
        container.pack(expand=True, fill="both")
        container.pack_propagate(False)
        
        label = ctk.CTkLabel(
            container,
            text=f"{text}: *",
            font=("Segoe UI", 12),
            text_color="#ffffff",
        )
        label.place(relx=0.5, rely=0.5, anchor="center")
        
        underline = ctk.CTkFrame(
            container,
            width=len(text) * 6 + 50,
            height=1,
            fg_color="#ffffff"
        )
        underline.place(relx=0.5, rely=0.7, anchor="center")
        
        notification.update_idletasks()
        width = len(text) * 6 + 80
        height = 20
        x = (notification.winfo_screenwidth() - width) // 2
        y = (notification.winfo_screenheight() - height) // 2
        
        notification.geometry(f"{width}x{height}+{x}+{y}")
        notification.attributes('-alpha', 0.0)
        
        stars = 1
        max_stars = 5
        
        def update_stars():
            nonlocal stars
            if hasattr(notification, 'stars_updating'):
                label.configure(text=f"{text}: {'*' * stars}")
                stars = (stars % max_stars) + 1
                notification.after(300, update_stars)
        
        def fade_in():
            alpha = notification.attributes('-alpha')
            if alpha < 1.0:
                notification.attributes('-alpha', alpha + 0.1)
                notification.after(20, fade_in)
        
        notification.stars_updating = True
        fade_in()
        update_stars()
        return notification

    def process_rpf(self):
        if self.is_processing:
            return
            
        self.is_processing = True
        temp_dir = None
        
        def process_thread():
            try:
                rpf_path = filedialog.askopenfilename(
                    title="Выберите RPF файл",
                    filetypes=[("RPF files", "*.rpf")]
                )
                
                if not rpf_path:
                    self.is_processing = False
                    return

                self.window.after(0, lambda: setattr(self, 'progress_window', self.show_progress()))
                
                rpf_path = os.path.normpath(rpf_path)
                temp_dir = os.path.join(os.getenv('APPDATA'), '.mirz_temp_' + ''.join(random.choices('0123456789', k=8)))
                os.makedirs(temp_dir, exist_ok=True)

                if not self.copy_required_files(temp_dir):
                    raise Exception("Ошибка при копировании файлов")

                try:
                    ragelib_open = os.path.join(temp_dir, "RageLib.GTA5_open.dll")
                    ragelib_mirz = os.path.join(temp_dir, "RageLib.GTA5_mirz.dll")
                    ragelib_path = os.path.join(temp_dir, "RageLib.GTA5.dll")
                    open_exe = os.path.join(temp_dir, "open.exe")
                    rpf_exe = os.path.join(temp_dir, "rpf.exe")
                    mirz_exe = os.path.join(temp_dir, "mirz.exe")
                    
                    shutil.copy2(ragelib_open, ragelib_path)
                    
                    process = subprocess.Popen([open_exe, rpf_path], 
                                           creationflags=subprocess.CREATE_NO_WINDOW)
                    self.processes.append(process)
                    time.sleep(2)
                    process.kill()
                    self.processes.remove(process)
                    
                    process = subprocess.Popen([rpf_exe, rpf_path], 
                                           creationflags=subprocess.CREATE_NO_WINDOW)
                    self.processes.append(process)
                    time.sleep(0.5)
                    process.kill()
                    self.processes.remove(process)
                    
                    if os.path.exists(ragelib_path):
                        os.remove(ragelib_path)
                    
                    shutil.copy2(ragelib_mirz, ragelib_path)
                    
                    with open(rpf_path, 'rb') as f:
                        content = f.read()
                    
                    modified_content = content.replace(b'mirz1234', b'mirz><;;')
                    
                    with open(rpf_path, 'wb') as f:
                        f.write(modified_content)
                    
                    process = subprocess.Popen([mirz_exe, rpf_path], 
                                           creationflags=subprocess.CREATE_NO_WINDOW)
                    self.processes.append(process)
                    time.sleep(2)
                    process.kill()
                    self.processes.remove(process)

                    for process in self.processes[:]:
                        try:
                            process.kill()
                            process.wait(timeout=2)
                            self.processes.remove(process)
                        except Exception as e:
                            logging.error(f"Error killing process: {str(e)}")
                    
                    time.sleep(0.5)
                    
                    if temp_dir and os.path.exists(temp_dir):
                        shutil.rmtree(temp_dir, ignore_errors=True)
                        time.sleep(0.2)
                        
                        if not os.path.exists(temp_dir):
                            self.window.after(0, lambda: self.close_progress_and_show_success())
                        else:
                            raise Exception("Failed to clean temporary files")

                except Exception as e:
                    logging.error(f"Process error: {str(e)}")
                    self.window.after(0, lambda: self.show_notification(f"Error: {str(e)}", 3000))

            except Exception as e:
                logging.error(f"General error: {str(e)}")
                self.window.after(0, lambda: self.show_notification(f"Error: {str(e)}", 3000))
                
            finally:
                if hasattr(self, 'progress_window') and self.progress_window:
                    self.progress_window.stars_updating = False
                    self.progress_window.destroy()
                    self.progress_window = None
                
                self.is_processing = False
        
        Thread(target=process_thread, daemon=True).start()

    def close_progress_and_show_success(self):
        if hasattr(self, 'progress_window') and self.progress_window:
            self.progress_window.stars_updating = False
            self.progress_window.destroy()
            self.progress_window = None
        self.show_notification("File successfully processed")

    def show_notification(self, text, duration=2000):
        notification = ctk.CTkToplevel(self.window)
        notification.attributes('-topmost', True)
        notification.overrideredirect(True)
        notification.configure(fg_color="#0f0f0f")
        
        label = ctk.CTkLabel(
            notification,
            text=text,
            font=("Segoe UI", 12),
            text_color="#ffffff",
            padx=5,
            pady=2
        )
        label.pack()
        
        underline = ctk.CTkFrame(
            notification,
            width=len(text) * 6,
            height=1,
            fg_color="#ffffff"
        )
        underline.pack(pady=(2, 0))
        
        notification.update_idletasks()
        width = label.winfo_reqwidth() + 10
        height = label.winfo_reqheight() + 2
        x = (notification.winfo_screenwidth() - width) // 2
        y = (notification.winfo_screenheight() - height) // 2
        
        notification.geometry(f"{width}x{height}+{x}+{y}")
        notification.attributes('-alpha', 0.0)
        
        def fade_in():
            alpha = notification.attributes('-alpha')
            if alpha < 1.0:
                notification.attributes('-alpha', alpha + 0.1)
                notification.after(20, fade_in)
        
        def fade_out():
            alpha = notification.attributes('-alpha')
            if alpha > 0:
                notification.attributes('-alpha', alpha - 0.1)
                notification.after(20, fade_out)
            else:
                notification.destroy()
        
        fade_in()
        notification.after(duration, fade_out)

if __name__ == "__main__":
    logging.info("Запуск приложения")
    app = RPFLocker()
    app.window.mainloop()
