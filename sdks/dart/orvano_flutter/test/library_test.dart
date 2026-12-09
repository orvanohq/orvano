import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

void main() {
  group('the library (AC-10)', () {
    test('hands on the Dart client library, so one import is enough', () {
      // Types from package:orvano reach the app through orvano_flutter.
      const Type client = Orvano;
      expect(client, isNotNull);
      expect(OrvanoFlutter, isNotNull);
    });

    test(
      'hands on the query builders with no clash beside material.dart (spec 0036, AC-13)',
      () {
        // Flutter's Table and Column stay usable next to the SDK's Orvano and Row prefixed names.
        const Type flutterTable = Table;
        const Type flutterColumn = Column;
        const List<Type> builders = [
          OrvanoDb,
          RowQuery,
          TableQuery,
          OrvanoTable,
          OrvanoColumn,
          OrvanoFilter,
          RowInsert,
          RowUpdate,
          RowJson,
          OrvanoRowHiddenException,
        ];
        expect(flutterTable, isNot(flutterColumn));
        expect(builders, hasLength(10));
      },
    );

    test('exports orvano.dart and never server.dart', () {
      final library = File('lib/orvano_flutter.dart').readAsStringSync();
      expect(library, contains("export 'package:orvano/orvano.dart';"));
      expect(library, isNot(contains('server.dart')));
    });
  });
}
