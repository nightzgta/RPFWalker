// Портировано из Archive Tool by Mauro (MIT License, Copyright (c) 2026 Mauro):
// оттуда взяты список погодных типов и сама идея размножать w_extrasunny.xml подстановкой токена.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace CodeWalker.Tools
{
    /// <summary>
    /// Готовый файл погоды: как назвать и что положить внутрь.
    /// </summary>
    public sealed class GeneratedWeatherFile
    {
        internal GeneratedWeatherFile(string weatherName, string fileName, string content)
        {
            WeatherName = weatherName;
            FileName = fileName;
            Content = content;
        }

        /// <summary>Имя погоды в верхнем регистре - то, что подставлено вместо EXTRASUNNY.</summary>
        public string WeatherName { get; }

        public string FileName { get; }

        public string Content { get; }

        public override string ToString()
        {
            return FileName;
        }
    }

    /// <summary>
    /// Делает из одного w_extrasunny.xml полный набор timecycle-файлов погоды: в копии заменяется
    /// токен EXTRASUNNY на имя нужной погоды, файл называется w_&lt;имя&gt;.xml.
    ///
    /// Только строки: класс ничего не читает и не пишет. Куда лягут файлы - в папку на диске или
    /// прямо в .rpf - решает вызывающая сторона.
    /// </summary>
    public static class WeatherTool
    {
        /// <summary>
        /// Погоды, которые нужно сгенерировать. Сам EXTRASUNNY не входит: он и есть исходник.
        /// </summary>
        public static IReadOnlyList<string> WeatherNames
        {
            get { return Names; }
        }

        /// <summary>Токен, который ищется в исходном xml и заменяется на имя погоды.</summary>
        public static string SourceToken
        {
            get { return Token; }
        }

        /// <summary>
        /// Есть ли в тексте токен для замены. Сравнение регистрозависимое: замена тоже
        /// регистрозависимая, и на файле с "extrasunny" в нижнем регистре она молча не сработает.
        /// </summary>
        public static bool LooksLikeWeatherXml(string xmlContent)
        {
            if (string.IsNullOrEmpty(xmlContent)) return false;
            return xmlContent.IndexOf(Token, StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// По файлу на каждую погоду из <see cref="WeatherNames"/>. Пустой список, если токена
        /// в тексте нет - иначе получился бы набор одинаковых копий исходника.
        /// </summary>
        public static IReadOnlyList<GeneratedWeatherFile> Generate(string xmlContent)
        {
            if (!LooksLikeWeatherXml(xmlContent)) return EmptyFiles;

            var files = new List<GeneratedWeatherFile>(Names.Count);
            foreach (var name in Names)
            {
                files.Add(new GeneratedWeatherFile(name, BuildFileName(name), xmlContent.Replace(Token, name)));
            }
            return files.AsReadOnly();
        }

        /// <summary>"RAIN_HALLOWEEN" -&gt; "w_rain_halloween.xml".</summary>
        public static string BuildFileName(string weatherName)
        {
            if (string.IsNullOrEmpty(weatherName)) return null;
            return FileNamePrefix + weatherName.ToLowerInvariant() + FileNameExtension;
        }

        private const string Token = "EXTRASUNNY";
        private const string FileNamePrefix = "w_";
        private const string FileNameExtension = ".xml";

        // Имя файла и подставляемый токен - одна и та же строка в разном регистре, подчёркивания
        // сохраняются в обоих. Оригинальный Archive Tool резал их в имени файла
        // (RAIN_HALLOWEEN -> w_rainhalloween.xml); имена timecycle-файлов игра не выводит из имени
        // погоды, а берёт из TimeCycleFilename в weather.xml, так что расхождение имени с токеном
        // ничем не оправдано и ломает совпадение с тем, что лежит в игре.
        private static readonly IReadOnlyList<string> Names = new ReadOnlyCollection<string>(new[]
        {
            "CLEAR",
            "CLEARING",
            "CLOUDS",
            "FOGGY",
            "HALLOWEEN",
            "NEUTRAL",
            "OVERCAST",
            "RAIN",
            "SMOG",
            "SNOW",
            "SNOWLIGHT",
            "THUNDER",
            "XMAS",
            "BLIZZARD",
            "RAIN_HALLOWEEN",
            "SNOW_HALLOWEEN",
        });

        private static readonly IReadOnlyList<GeneratedWeatherFile> EmptyFiles =
            Array.AsReadOnly(new GeneratedWeatherFile[0]);
    }
}
