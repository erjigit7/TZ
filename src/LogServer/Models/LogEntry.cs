using System.Net;

namespace LogServer.Models;

/// <summary>
/// Иммутабельная запись лога, проходящая по конвейеру.
/// </summary>
/// <param name="ReceivedUtc">Время приёма на сервере.</param>
/// <param name="RemoteEndpoint">Откуда пришло сообщение.</param>
/// <param name="Payload">
/// Уже разобранная строка лога (без перевода строки). Решение использовать <see cref="string"/>
/// здесь обосновано тем, что строка пересекает границу async-конвейера: <see cref="Span{T}"/>
/// и <see cref="ReadOnlyMemory{T}"/> в Channel<T> мы передать не можем, а пулинг массивов
/// привёл бы к более рискованной и менее читаемой ownership-модели. Выделение строки делается
/// один раз — на границе парсера; дальше работаем по ссылке.
/// </param>
public readonly record struct LogEntry(
    DateTime ReceivedUtc,
    EndPoint? RemoteEndpoint,
    string Payload);
